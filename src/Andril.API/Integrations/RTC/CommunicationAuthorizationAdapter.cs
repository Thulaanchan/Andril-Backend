using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Andril.Common.Accounts.Eligibility;
using Andril.Common.Accounts.Profiles;
using Andril.API.Authorization.Hobbies;
using Andril.API.Extensions;
using Andril.Communication.Calls.Development;
using Andril.Communication.Interfaces;
using Andril.Groups.Entities;
using Andril.Groups.Policies;
using Andril.Hobbies.Connections;
using Andril.Hobbies.Interfaces;
using Andril.Learning.Activities;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Andril.Shared.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Integrations.RTC;

/// <summary>
/// Authoritative concrete cross-member communication adapter (M4/M5).
/// Enforces fail-closed access control over chat, signaling, and real-time operations:
/// <list type="bullet">
/// <item><description>Resolves authenticated caller to internal Account and Profile ID via <see cref="IPrivateProfileService"/> and <see cref="AccountsDbContext"/>.</description></item>
/// <item><description>Strictly enforces adult eligibility (18+) without unsafe age fallbacks.</description></item>
/// <item><description>Evaluates active mutual-match standing and safety decisions via <see cref="IChatMatchAuthorizationVerifier"/> and <see cref="SocialDbContext"/>.</description></item>
/// <item><description>Evaluates group participation, active membership, and genuine group lifecycle state via <see cref="GroupsDbContext"/> and <see cref="GroupParticipationAuthorizationPolicy"/>.</description></item>
/// <item><description>Enforces strict cross-module isolation and session freshness verification.</description></item>
/// <item><description>Zero information leakage: denials return null or standard status without disclosing internal IDs.</description></item>
/// </list>
/// </summary>
public sealed class CommunicationAuthorizationAdapter : IChatAccessAuthorizer
{
    private readonly ICurrentUser _currentUser;
    private readonly IPrivateProfileService _profileService;
    private readonly IChatMatchAuthorizationVerifier _matchVerifier;
    private readonly AccountsDbContext? _accountsDb;
    private readonly DbContextOptions<SocialDbContext>? _socialDbOptions;
    private readonly DbContextOptions<GroupsDbContext>? _groupsDbOptions;
    private readonly TimeProvider _clock;
    private readonly IProviderCurrentSessionReader? _sessionReader;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly DevelopmentCallRepository? _callRepository;
    private readonly ICallDevelopmentAuthority? _callAuthority;
    private readonly IServerExecutionAuthority? _serverAuthority;
    private readonly IDbContextFactory<HobbiesCommunityDbContext>? _hobbiesDbFactory;
    private readonly IGalleryActorContext? _hobbiesActorContext;
    private readonly ILearningConnectionAccessReader? _learningConnectionAccessReader;

    public CommunicationAuthorizationAdapter(
        ICurrentUser currentUser,
        IPrivateProfileService profileService,
        IChatMatchAuthorizationVerifier matchVerifier,
        AccountsDbContext? accountsDb = null,
        DbContextOptions<SocialDbContext>? socialDbOptions = null,
        DbContextOptions<GroupsDbContext>? groupsDbOptions = null,
        TimeProvider? clock = null)
        : this(currentUser, profileService, matchVerifier, accountsDb, socialDbOptions, groupsDbOptions, clock, null, null, null, null, null)
    {
    }

    internal CommunicationAuthorizationAdapter(
        ICurrentUser currentUser,
        IPrivateProfileService profileService,
        IChatMatchAuthorizationVerifier matchVerifier,
        AccountsDbContext? accountsDb,
        DbContextOptions<SocialDbContext>? socialDbOptions,
        DbContextOptions<GroupsDbContext>? groupsDbOptions,
        TimeProvider? clock,
        IProviderCurrentSessionReader? sessionReader,
        IHttpContextAccessor? httpContextAccessor,
        DevelopmentCallRepository? callRepository = null,
        ICallDevelopmentAuthority? callAuthority = null,
        IServerExecutionAuthority? serverAuthority = null,
        IDbContextFactory<HobbiesCommunityDbContext>? hobbiesDbFactory = null,
        IGalleryActorContext? hobbiesActorContext = null,
        ILearningConnectionAccessReader? learningConnectionAccessReader = null)
    {
        _currentUser = currentUser ?? throw new ArgumentNullException(nameof(currentUser));
        _profileService = profileService ?? throw new ArgumentNullException(nameof(profileService));
        _matchVerifier = matchVerifier ?? throw new ArgumentNullException(nameof(matchVerifier));
        _accountsDb = accountsDb;
        _socialDbOptions = socialDbOptions;
        _groupsDbOptions = groupsDbOptions;
        _clock = clock ?? TimeProvider.System;
        _sessionReader = sessionReader;
        _httpContextAccessor = httpContextAccessor;
        _callRepository = callRepository;
        _callAuthority = callAuthority;
        _serverAuthority = serverAuthority;
        _hobbiesDbFactory = hobbiesDbFactory;
        _hobbiesActorContext = hobbiesActorContext;
        _learningConnectionAccessReader = learningConnectionAccessReader;
    }

    /// <inheritdoc />
    public async Task<ChatAuthorizedActor?> AuthorizeConversationAsync(
        ChatModule module,
        Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // 1. Validate target identity and module
        if (!Enum.IsDefined(module) || conversationId == Guid.Empty)
        {
            return null;
        }

        // 2. Verified caller subject check
        if (!_currentUser.IsAuthenticated || _currentUser.UserId is not Guid subjectId || subjectId == Guid.Empty)
        {
            return null;
        }

        // 2b. M2 Provider current session verification (Tasks 31, 32, 51 & 52)
        // Strictly fail closed: Missing mandatory authority, context, or session claim must deny.
        if (_sessionReader is null)
        {
            return null;
        }

        if (_httpContextAccessor?.HttpContext is not { } httpContext)
        {
            return null;
        }

        var sessionClaim = httpContext.User.FindFirst("session_id")?.Value;
        if (string.IsNullOrWhiteSpace(sessionClaim) || !Guid.TryParse(sessionClaim, out var sessionId) || sessionId == Guid.Empty)
        {
            return null;
        }

        try
        {
            var upstream = await _sessionReader.ReadAsync(subjectId, sessionId, cancellationToken);
            var now = _clock.GetUtcNow();
            if (upstream is null || !upstream.Valid || upstream.Subject != subjectId || upstream.Session != sessionId
                || (upstream.ValidUntil is { } until && until <= now))
            {
                return null;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }

        var moduleName = module switch
        {
            ChatModule.Learning => GroupParticipationAuthorizationPolicy.LearningModule,
            ChatModule.Hobbies => GroupParticipationAuthorizationPolicy.HobbiesModule,
            ChatModule.Social => GroupParticipationAuthorizationPolicy.SocialModule,
            _ => null
        };

        if (moduleName is null)
        {
            return null;
        }

        try
        {
            // 3. Resolve profile via IPrivateProfileService
            var profile = await _profileService.GetAsync(moduleName, cancellationToken);
            if (profile is null || profile.ProfileId == Guid.Empty)
            {
                return null;
            }

            // 4. Require genuine internal account & demographics (fail closed - no default age or fallback identity)
            if (_accountsDb is null)
            {
                return null;
            }

            var account = await _accountsDb.Accounts.AsNoTracking()
                .Where(a => a.SupabaseUserId == subjectId)
                .Select(a => new { a.Id })
                .FirstOrDefaultAsync(cancellationToken);

            if (account is null || account.Id == Guid.Empty)
            {
                return null;
            }

            var (standingValid, callerAgeValue) = await ReadAccountStandingForModuleAsync(
                subjectId, profile.ProfileId, account.Id, moduleName, cancellationToken);
            if (!standingValid || callerAgeValue is not int callerAge)
            {
                return null;
            }

            // 5. Module-specific communication authorization
            Guid? directPeerProfileId = null;
            if (module == ChatModule.Social)
            {
                // Social age-gate: 18+ strictly required
                if (callerAge < GroupParticipationAuthorizationPolicy.SocialZoneMinimumAge)
                {
                    return null;
                }

                // Check if target conversation represents a Social Zone group
                bool isZoneGroup = false;
                if (_groupsDbOptions is not null)
                {
                    await using var groupsDb = new GroupsDbContext(_groupsDbOptions);
                    var groupInfo = await groupsDb.Database.SqlQuery<GroupStateRow>($"""
                        SELECT is_active AS "IsActive", is_open AS "IsOpen"
                        FROM andril_groups.groups
                        WHERE id = {conversationId} AND module = 'social' AND kind = {(int)GroupKind.Zone}
                        """).FirstOrDefaultAsync(cancellationToken);

                    if (groupInfo is not null)
                    {
                        isZoneGroup = true;
                        if (!groupInfo.IsActive)
                        {
                            return null;
                        }

                        var isMember = await groupsDb.Database.SqlQuery<bool>($"""
                            SELECT EXISTS(
                                SELECT 1 FROM andril_groups.memberships
                                WHERE group_id = {conversationId} AND module = 'social'
                                  AND profile_id = {profile.ProfileId} AND departed_at_utc IS NULL
                            ) AS "Value"
                            """).SingleAsync(cancellationToken);

                        if (!isMember)
                        {
                            return null;
                        }

                        var zoneScope = new GroupModuleScope("social", GroupKind.Zone);
                        var zoneResult = GroupParticipationAuthorizationPolicy.EvaluateParticipation(
                            zoneScope,
                            conversationId,
                            "social",
                            profile.ProfileId,
                            callerAge,
                            isGroupOpen: groupInfo.IsOpen);

                        if (zoneResult.Status != GroupParticipationAuthorizationStatus.Authorized &&
                            zoneResult.Status != GroupParticipationAuthorizationStatus.ClosedGroup)
                        {
                            return null;
                        }
                    }
                }

                // If not a Social Zone group, evaluate Direct Chat between matched Social profiles
                if (!isZoneGroup)
                {
                    if (_socialDbOptions is null)
                    {
                        return null;
                    }

                    await using var socialDb = new SocialDbContext(_socialDbOptions);

                    // Look up active match involving this conversation and caller profile
                    var match = await socialDb.Database.SqlQuery<MatchPairRow>($"""
                        SELECT first_profile_id AS "FirstProfileId", second_profile_id AS "SecondProfileId"
                        FROM andril_social.social_matches
                        WHERE id = {conversationId} AND state = 'active' AND revoked_at_utc IS NULL
                          AND (first_profile_id = {profile.ProfileId} OR second_profile_id = {profile.ProfileId})
                        """).FirstOrDefaultAsync(cancellationToken);

                    if (match is null)
                    {
                        return null;
                    }

                    var recipientProfileId = match.FirstProfileId == profile.ProfileId
                        ? match.SecondProfileId
                        : match.FirstProfileId;

                    if (recipientProfileId == Guid.Empty || recipientProfileId == profile.ProfileId)
                    {
                        return null;
                    }

                    // Safety decision boundary check - strictly fail closed if missing or not allowed
                    var safetyDecision = await socialDb.Database.SqlQuery<string>($"""
                        SELECT decision AS "Value"
                        FROM andril_social.social_safety_decision({profile.ProfileId}, {recipientProfileId})
                        """).SingleOrDefaultAsync(cancellationToken);

                    if (string.IsNullOrWhiteSpace(safetyDecision) || !string.Equals(safetyDecision, "allowed", StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }

                    // Reciprocal safety decision check
                    var peerSafetyDecision = await socialDb.Database.SqlQuery<string>($"""
                        SELECT decision AS "Value"
                        FROM andril_social.social_safety_decision({recipientProfileId}, {profile.ProfileId})
                        """).SingleOrDefaultAsync(cancellationToken);

                    if (string.IsNullOrWhiteSpace(peerSafetyDecision) || !string.Equals(peerSafetyDecision, "allowed", StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }

                    // Authoritative mutual-match verification
                    var isAuthorizedMatch = await _matchVerifier.VerifyActiveMatchAsync(
                        profile.ProfileId,
                        recipientProfileId,
                        cancellationToken);

                    if (!isAuthorizedMatch)
                    {
                        return null;
                    }

                    directPeerProfileId = recipientProfileId;
                }
            }
            else
            {
                // Learning (Classroom) / Hobbies (Club) group communication check
                var kind = module == ChatModule.Learning ? GroupKind.Classroom : GroupKind.Club;
                GroupStateRow? groupInfo = null;
                await using var groupsDb = _groupsDbOptions is null ? null : new GroupsDbContext(_groupsDbOptions);
                if (_groupsDbOptions is not null)
                {
                    groupInfo = await groupsDb!.Database.SqlQuery<GroupStateRow>($"""
                        SELECT is_active AS "IsActive", is_open AS "IsOpen"
                        FROM andril_groups.groups
                        WHERE id = {conversationId} AND module = {moduleName} AND kind = {(int)kind}
                        """).FirstOrDefaultAsync(cancellationToken);
                }

                if (groupInfo is null)
                {
                    Guid? directPeer = module switch
                    {
                        ChatModule.Hobbies => await ReadAcceptedHobbiesPeerAsync(
                            conversationId, profile.ProfileId, subjectId, cancellationToken),
                        ChatModule.Learning when _learningConnectionAccessReader is not null =>
                            await _learningConnectionAccessReader.ResolveAcceptedPeerProfileAsync(
                                conversationId, profile.ProfileId, cancellationToken),
                        _ => null
                    };
                    if (directPeer is not { } peerProfile || peerProfile == Guid.Empty || peerProfile == profile.ProfileId)
                        return null;

                    directPeerProfileId = peerProfile;
                }
                else
                {
                    if (!groupInfo.IsActive || groupsDb is null)
                        return null;

                    var isMember = await groupsDb.Database.SqlQuery<bool>($"""
                        SELECT EXISTS(
                            SELECT 1 FROM andril_groups.memberships
                            WHERE group_id = {conversationId} AND module = {moduleName}
                              AND profile_id = {profile.ProfileId} AND departed_at_utc IS NULL
                        ) AS "Value"
                        """).SingleAsync(cancellationToken);

                    if (!isMember)
                        return null;

                    var scope = new GroupModuleScope(moduleName, kind);

                    var groupResult = GroupParticipationAuthorizationPolicy.EvaluateParticipation(
                        scope,
                        conversationId,
                        moduleName,
                        profile.ProfileId,
                        callerAge: callerAge,
                        isGroupOpen: groupInfo.IsOpen);

                    if (groupResult.Status != GroupParticipationAuthorizationStatus.Authorized &&
                        groupResult.Status != GroupParticipationAuthorizationStatus.ClosedGroup)
                    {
                        return null;
                    }
                }
            }

            // 6. Caller session freshness check
            if (!_currentUser.IsAuthenticated || _currentUser.UserId != subjectId)
            {
                return null;
            }

            return new ChatAuthorizedActor(subjectId, account.Id, profile.ProfileId, module, conversationId)
            {
                DirectPeerProfileId = directPeerProfileId
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fail-closed with zero information leakage
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private async Task<Guid?> ReadAcceptedHobbiesPeerAsync(
        Guid connectionId,
        Guid actorProfileId,
        Guid subjectId,
        CancellationToken cancellationToken)
    {
        var httpContext = _httpContextAccessor?.HttpContext;
        if (_hobbiesDbFactory is null || _hobbiesActorContext is null || httpContext is null ||
            !_currentUser.IsAuthenticated || _currentUser.UserId != subjectId)
            return null;

        var actor = await HobbiesRuntimeSqlSessionHelper.ResolveAndBindActorAsync(
            httpContext, _hobbiesActorContext, cancellationToken);
        if (actor is not { IsActive: true, Module: "Hobbies" } || actor.ModuleProfileId != actorProfileId)
            return null;

        await using var db = await _hobbiesDbFactory.CreateDbContextAsync(cancellationToken);
        if (db.Database.CurrentTransaction is not null ||
            db.Database.GetDbConnection().State != System.Data.ConnectionState.Closed)
            return null;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var relationship = await db.HobbyConnections.AsNoTracking()
            .Where(x => x.Id == connectionId && x.Status == HobbiesConnectionStatus.Accepted &&
                        (x.RequesterProfileId == actorProfileId || x.RecipientProfileId == actorProfileId))
            .Select(x => new { x.RequesterProfileId, x.RecipientProfileId })
            .SingleOrDefaultAsync(cancellationToken);
        if (relationship is null)
            return null;

        var peerProfileId = relationship.RequesterProfileId == actorProfileId
            ? relationship.RecipientProfileId
            : relationship.RequesterProfileId;
        var blocked = await db.Database.SqlQuery<bool>($"""
            SELECT andril_hobbies.hobby_pair_blocked({actorProfileId}, {peerProfileId}) AS "Value"
            """).SingleAsync(cancellationToken);
        if (blocked)
            return null;

        await transaction.RollbackAsync(cancellationToken);
        return peerProfileId;
    }

    private async Task<(bool IsValid, int? Age)> ReadAccountStandingForModuleAsync(
        Guid subjectId,
        Guid profileId,
        Guid accountId,
        string moduleName,
        CancellationToken cancellationToken)
    {
        var ownsTx = _accountsDb!.Database.CurrentTransaction is null;
        await using var tx = ownsTx
            ? await _accountsDb.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
            await _accountsDb.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT set_config('andril.subject', {subjectId.ToString()}, true), set_config('andril.account', {accountId.ToString()}, true), set_config('andril.module', {moduleName}, true)",
                cancellationToken);

            var exists = await _accountsDb.Database.SqlQuery<bool>($"""
                SELECT EXISTS(
                    SELECT 1 FROM andril_identity.private_module_profiles
                    WHERE id = {profileId} AND account_id = {accountId} AND module = {moduleName}
                ) AS "Value"
                """).SingleAsync(cancellationToken);
            if (!exists)
                return (false, null);

            var ownerState = await _accountsDb.Database.SqlQuery<string>($"""
                SELECT state AS "Value"
                FROM andril_identity.account_owner_states
                WHERE account_id = {accountId}
                """).FirstOrDefaultAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(ownerState) || !string.Equals(ownerState, "Active", StringComparison.OrdinalIgnoreCase))
                return (false, null);

            var moduleLifecycle = await _accountsDb.Database.SqlQuery<string>($"""
                SELECT state AS "Value"
                FROM andril_identity.account_module_lifecycles
                WHERE account_id = {accountId} AND module = {moduleName}
                """).FirstOrDefaultAsync(cancellationToken);

            var moduleActive = !string.IsNullOrWhiteSpace(moduleLifecycle)
                && string.Equals(moduleLifecycle, "active", StringComparison.OrdinalIgnoreCase);
            if (!moduleActive && moduleLifecycle is null)
            {
                var starter = await _accountsDb.StarterMemberships.AsNoTracking()
                    .Where(s => s.AccountId == accountId && s.Module == moduleName)
                    .Select(s => new { s.SocialOptInAtUtc })
                    .FirstOrDefaultAsync(cancellationToken);
                moduleActive = starter is not null
                    && (!string.Equals(moduleName, GroupParticipationAuthorizationPolicy.SocialModule, StringComparison.Ordinal)
                        || starter.SocialOptInAtUtc is not null);
            }
            if (!moduleActive)
                return (false, null);

            var demographics = await _accountsDb.Demographics.AsNoTracking()
                .Where(d => d.AccountId == accountId)
                .Select(d => new { d.DateOfBirth })
                .FirstOrDefaultAsync(cancellationToken);
            if (demographics is null || demographics.DateOfBirth == default)
                return (false, null);

            var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
            return (true, AgeEligibilityPolicy.CalculateAge(demographics.DateOfBirth, today));
        }
        finally
        {
            if (tx is not null)
                await tx.RollbackAsync(CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public async Task<ChatAuthorizedActor?> AuthorizeModuleAsync(
        ChatModule module,
        CancellationToken cancellationToken = default)
    {
        var outcome = await AuthorizeAsync(
            new ChatAuthorizationRequest(ChatOperation.ListConversations, module, null),
            cancellationToken);
        if (outcome != ChatAuthorizationOutcome.Allowed ||
            _currentUser.UserId is not Guid subjectId ||
            _accountsDb is null)
        {
            return null;
        }

        var moduleName = module switch
        {
            ChatModule.Learning => GroupParticipationAuthorizationPolicy.LearningModule,
            ChatModule.Hobbies => GroupParticipationAuthorizationPolicy.HobbiesModule,
            ChatModule.Social => GroupParticipationAuthorizationPolicy.SocialModule,
            _ => null
        };
        if (moduleName is null)
            return null;

        var profile = await _profileService.GetAsync(moduleName, cancellationToken);
        var account = await _accountsDb.Accounts.AsNoTracking()
            .Where(a => a.SupabaseUserId == subjectId)
            .Select(a => new { a.Id })
            .FirstOrDefaultAsync(cancellationToken);

        if (profile is null || profile.ProfileId == Guid.Empty || account is null || account.Id == Guid.Empty)
            return null;

        return new ChatAuthorizedActor(subjectId, account.Id, profile.ProfileId, module, Guid.Empty);
    }

    /// <inheritdoc />
    public async Task<ChatAuthorizationOutcome> AuthorizeAsync(
        ChatAuthorizationRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request is null || !Enum.IsDefined(request.Operation) || !Enum.IsDefined(request.Module))
        {
            return ChatAuthorizationOutcome.Denied;
        }

        if (!_currentUser.IsAuthenticated || _currentUser.UserId is not Guid subjectId || subjectId == Guid.Empty)
        {
            return ChatAuthorizationOutcome.Denied;
        }

        // M2 Provider current session verification (Tasks 31, 32, 51 & 52)
        // Strictly fail closed: Missing mandatory authority, context, or session claim must deny.
        if (_sessionReader is null)
        {
            return ChatAuthorizationOutcome.Denied;
        }

        if (_httpContextAccessor?.HttpContext is not { } httpContext)
        {
            return ChatAuthorizationOutcome.Denied;
        }

        var sessionClaim = httpContext.User.FindFirst("session_id")?.Value;
        if (string.IsNullOrWhiteSpace(sessionClaim) || !Guid.TryParse(sessionClaim, out var sessionId) || sessionId == Guid.Empty)
        {
            return ChatAuthorizationOutcome.Denied;
        }

        try
        {
            var upstream = await _sessionReader.ReadAsync(subjectId, sessionId, cancellationToken);
            var now = _clock.GetUtcNow();
            if (upstream is null || !upstream.Valid || upstream.Subject != subjectId || upstream.Session != sessionId
                || (upstream.ValidUntil is { } until && until <= now))
            {
                return ChatAuthorizationOutcome.Denied;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ChatAuthorizationOutcome.Denied;
        }

        try
        {
            var moduleName = request.Module switch
            {
                ChatModule.Learning => GroupParticipationAuthorizationPolicy.LearningModule,
                ChatModule.Hobbies => GroupParticipationAuthorizationPolicy.HobbiesModule,
                ChatModule.Social => GroupParticipationAuthorizationPolicy.SocialModule,
                _ => null
            };

            if (moduleName is null)
            {
                return ChatAuthorizationOutcome.Denied;
            }

            if (request.Operation == ChatOperation.ListConversations)
            {
                if (request.ConversationId is not null)
                {
                    return ChatAuthorizationOutcome.Denied;
                }

                // Verify genuine profile exists
                var profile = await _profileService.GetAsync(moduleName, cancellationToken);
                if (profile is null || profile.ProfileId == Guid.Empty)
                {
                    return ChatAuthorizationOutcome.Denied;
                }

                // Verify account & demographics standing
                if (_accountsDb is null)
                {
                    return ChatAuthorizationOutcome.Denied;
                }

                var account = await _accountsDb.Accounts.AsNoTracking()
                    .Where(a => a.SupabaseUserId == subjectId)
                    .Select(a => new { a.Id })
                    .FirstOrDefaultAsync(cancellationToken);

                if (account is null)
                {
                    return ChatAuthorizationOutcome.Denied;
                }

                var (standingValid, callerAgeValue) = await ReadAccountStandingForModuleAsync(
                    subjectId, profile.ProfileId, account.Id, moduleName, cancellationToken);
                if (!standingValid || callerAgeValue is not int callerAge)
                {
                    return ChatAuthorizationOutcome.Denied;
                }

                if (request.Module == ChatModule.Social
                    && callerAge < GroupParticipationAuthorizationPolicy.SocialZoneMinimumAge)
                {
                    return ChatAuthorizationOutcome.Denied;
                }

                return ChatAuthorizationOutcome.Allowed;
            }

            if (request.ConversationId is null || request.ConversationId == Guid.Empty)
            {
                return ChatAuthorizationOutcome.Denied;
            }

            // Operation-specific conversation authorization
            var actor = await AuthorizeConversationAsync(request.Module, request.ConversationId.Value, cancellationToken);
            if (actor is null)
            {
                return ChatAuthorizationOutcome.Denied;
            }

            // Operation-specific permissions
            if (request.Operation is ChatOperation.ReadConversationDetails or ChatOperation.ReadMessageHistory)
            {
                return ChatAuthorizationOutcome.Allowed;
            }

            if (request.Operation == ChatOperation.SubmitMessage)
            {
                int expectedKind = request.Module switch
                {
                    ChatModule.Learning => (int)GroupKind.Classroom,
                    ChatModule.Hobbies => (int)GroupKind.Club,
                    ChatModule.Social => (int)GroupKind.Zone,
                    _ => 0
                };

                // Group message submission strictly requires an active and OPEN group with active membership
                if (_groupsDbOptions is not null && expectedKind > 0)
                {
                    await using var groupsDb = new GroupsDbContext(_groupsDbOptions);
                    var groupInfo = await groupsDb.Database.SqlQuery<GroupStateRow>($"""
                        SELECT is_active AS "IsActive", is_open AS "IsOpen"
                        FROM andril_groups.groups
                        WHERE id = {request.ConversationId.Value} AND module = {moduleName} AND kind = {expectedKind}
                        """).FirstOrDefaultAsync(cancellationToken);

                    if (groupInfo is not null)
                    {
                        if (!groupInfo.IsActive || !groupInfo.IsOpen)
                        {
                            return ChatAuthorizationOutcome.Denied;
                        }

                        var isMember = await groupsDb.Database.SqlQuery<bool>($"""
                            SELECT EXISTS(
                                SELECT 1 FROM andril_groups.memberships
                                WHERE group_id = {request.ConversationId.Value} AND module = {moduleName}
                                  AND profile_id = {actor.ModuleProfileId} AND departed_at_utc IS NULL
                            ) AS "Value"
                            """).SingleAsync(cancellationToken);

                        return isMember ? ChatAuthorizationOutcome.Allowed : ChatAuthorizationOutcome.Denied;
                    }
                }

                // If Social direct match, revalidate active match and reciprocal safety clearance
                if (request.Module == ChatModule.Social && _socialDbOptions is not null)
                {
                    await using var socialDb = new SocialDbContext(_socialDbOptions);
                    var match = await socialDb.Database.SqlQuery<MatchPairRow>($"""
                        SELECT first_profile_id AS "FirstProfileId", second_profile_id AS "SecondProfileId"
                        FROM andril_social.social_matches
                        WHERE id = {request.ConversationId.Value} AND state = 'active' AND revoked_at_utc IS NULL
                          AND (first_profile_id = {actor.ModuleProfileId} OR second_profile_id = {actor.ModuleProfileId})
                        """).FirstOrDefaultAsync(cancellationToken);

                    if (match is null)
                    {
                        return ChatAuthorizationOutcome.Denied;
                    }

                    var peerProfileId = match.FirstProfileId == actor.ModuleProfileId ? match.SecondProfileId : match.FirstProfileId;
                    var safetyDecision = await socialDb.Database.SqlQuery<string>($"""
                        SELECT decision AS "Value"
                        FROM andril_social.social_safety_decision({actor.ModuleProfileId}, {peerProfileId})
                        """).SingleOrDefaultAsync(cancellationToken);

                    if (!string.Equals(safetyDecision, "allowed", StringComparison.OrdinalIgnoreCase))
                    {
                        return ChatAuthorizationOutcome.Denied;
                    }

                    var peerSafetyDecision = await socialDb.Database.SqlQuery<string>($"""
                        SELECT decision AS "Value"
                        FROM andril_social.social_safety_decision({peerProfileId}, {actor.ModuleProfileId})
                        """).SingleOrDefaultAsync(cancellationToken);

                    if (!string.Equals(peerSafetyDecision, "allowed", StringComparison.OrdinalIgnoreCase))
                    {
                        return ChatAuthorizationOutcome.Denied;
                    }

                    return ChatAuthorizationOutcome.Allowed;
                }

                // Strictly fail closed: missing authoritative group or relationship evidence denies
                return ChatAuthorizationOutcome.Denied;
            }

            return ChatAuthorizationOutcome.Denied;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ChatAuthorizationOutcome.Unavailable;
        }
    }

    /// <summary>
    /// Evaluates direct mutual-match standing between two Social profiles.
    /// </summary>
    public Task<bool> VerifyMutualMatchStandingAsync(
        Guid initiatorProfileId,
        Guid recipientProfileId,
        CancellationToken cancellationToken = default) =>
        _matchVerifier.VerifyActiveMatchAsync(initiatorProfileId, recipientProfileId, cancellationToken);

    /// <summary>
    /// Evaluates group participation policy for real-time group communication.
    /// </summary>
    public GroupParticipationAuthorizationResult EvaluateGroupCommunicationParticipation(
        GroupModuleScope groupScope,
        Guid groupId,
        string callerModule,
        Guid callerProfileId,
        int callerAge,
        bool isGroupOpen) =>
        GroupParticipationAuthorizationPolicy.EvaluateParticipation(
            groupScope,
            groupId,
            callerModule,
            callerProfileId,
            callerAge,
            isGroupOpen);

    /// <summary>
    /// Comprehensive operation-specific RTC authorization (M4/M5).
    /// Covers initiation, acceptance, admission, credentials, reconnection, continuation, termination, and trusted cleanup.
    /// Strictly requires active standing, open group (or mutual match), reciprocal safety clearance, and valid session.
    /// </summary>
    public Task<bool> AuthorizeCallOperationAsync(
        ChatModule module,
        Guid conversationId,
        string operation,
        CancellationToken cancellationToken = default) =>
        AuthorizeCallOperationAsync(module, conversationId, operation, null, cancellationToken);

    /// <summary>
    /// Comprehensive operation-specific RTC authorization with genuine call-specific evidence binding (Tasks 53 & 54).
    /// Replaces superficial callId validation with genuine call-specific participant and conversation evidence using M4 contracts.
    /// Integrates actual M4 call-host authorization rather than substituting helper methods or operation strings.
    /// </summary>
    public async Task<bool> AuthorizeCallOperationAsync(
        ChatModule module,
        Guid conversationId,
        string operation,
        Guid? callId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(operation))
        {
            return false;
        }

        // Trusted server cleanup is strictly separated from ordinary participant call operations
        if (string.Equals(operation, ServerExecutionOperations.Cleanup, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Map and validate operation using canonical M4 CallOperation contract
        if (!Enum.TryParse<CallOperation>(operation, ignoreCase: true, out var callOp))
        {
            return false;
        }

        // Task 62: Require exact callId for existing-call operations
        bool isExistingCallOp = callOp switch
        {
            CallOperation.Receive or CallOperation.Inspect or CallOperation.Accept or
            CallOperation.Reject or CallOperation.Cancel or CallOperation.End or
            CallOperation.Credentials or CallOperation.Reconnect or CallOperation.Disconnect => true,
            _ => false
        };

        if (isExistingCallOp && (!callId.HasValue || callId.Value == Guid.Empty))
        {
            return false;
        }

        // Call-specific evidence check using genuine M4 call contracts
        CallSession? callSession = null;
        if (callId.HasValue)
        {
            if (callId.Value == Guid.Empty)
            {
                return false;
            }

            // Genuine M4 call session resolution from authoritative repository
            if (_callRepository is null)
            {
                return false;
            }

            await _callRepository.Gate.WaitAsync(cancellationToken);
            try
            {
                if (!_callRepository.Calls.TryGetValue(callId.Value, out callSession) || callSession is null)
                {
                    return false;
                }
            }
            finally
            {
                _callRepository.Gate.Release();
            }

            // Enforce exact module and conversation binding (Task 56 & 62: wrong conversation / wrong module)
            if (callSession.ConversationId != conversationId || callSession.Module != module)
            {
                return false;
            }
        }

        // Authorize actor conversation access (verifies authentication, profile, session authority, eligibility)
        var actor = await AuthorizeConversationAsync(module, conversationId, cancellationToken);
        if (actor is null)
        {
            return false;
        }

        bool isCaller = false;
        bool isCallee = false;
        if (callSession is not null)
        {
            isCaller = callSession.Caller.Subject == actor.VerifiedSubjectId &&
                       callSession.Caller.Profile.ModuleProfileId == actor.ModuleProfileId;
            isCallee = callSession.Callee.Subject == actor.VerifiedSubjectId &&
                       callSession.Callee.Profile.ModuleProfileId == actor.ModuleProfileId;

            // Task 62: Strictly enforce participant identity binding (wrong participant)
            if (!isCaller && !isCallee)
            {
                return false;
            }

            // Callee-only operations
            if ((callOp == CallOperation.Accept || callOp == CallOperation.Reject) && !isCallee)
            {
                return false;
            }

            // Caller-only operations
            if (callOp == CallOperation.Cancel && !isCaller)
            {
                return false;
            }

            // For non-termination operations, terminated calls deny
            bool isTerminationOp = callOp is CallOperation.End or CallOperation.Disconnect or CallOperation.Cancel or CallOperation.Reject;
            if (callSession.Terminal && !isTerminationOp)
            {
                return false;
            }
        }

        // Tasks 61 & 64: Remove optional RTC authority bypass and integrate actual M4 host authority
        if (_callAuthority is null)
        {
            return false;
        }

        var actorContext = await _callAuthority.ResolveAsync(actor.VerifiedSubjectId, module, cancellationToken);
        if (actorContext is null)
        {
            return false;
        }

        if (!await _callAuthority.AuthorizeAsync(actorContext, callOp, conversationId, callSession, cancellationToken))
        {
            return false;
        }

        // Positive RTC operations strictly require an active AND open group
        if (_groupsDbOptions is not null)
        {
            int expectedKind = module switch
            {
                ChatModule.Learning => (int)GroupKind.Classroom,
                ChatModule.Hobbies => (int)GroupKind.Club,
                ChatModule.Social => (int)GroupKind.Zone,
                _ => 0
            };

            var moduleName = module switch
            {
                ChatModule.Learning => "learning",
                ChatModule.Hobbies => "hobbies",
                ChatModule.Social => "social",
                _ => null
            };

            if (expectedKind > 0 && moduleName is not null)
            {
                await using var groupsDb = new GroupsDbContext(_groupsDbOptions);
                var groupInfo = await groupsDb.Database.SqlQuery<GroupStateRow>($"""
                    SELECT is_active AS "IsActive", is_open AS "IsOpen"
                    FROM andril_groups.groups
                    WHERE id = {conversationId} AND module = {moduleName} AND kind = {expectedKind}
                    """).FirstOrDefaultAsync(cancellationToken);

                if (groupInfo is not null)
                {
                    if (!groupInfo.IsActive || !groupInfo.IsOpen)
                    {
                        return false;
                    }

                    return await groupsDb.Database.SqlQuery<bool>($"""
                        SELECT EXISTS(
                            SELECT 1 FROM andril_groups.memberships
                            WHERE group_id = {conversationId} AND module = {moduleName}
                              AND profile_id = {actor.ModuleProfileId} AND departed_at_utc IS NULL
                        ) AS "Value"
                        """).SingleAsync(cancellationToken);
                }
            }
        }

        // If direct match, verify active match and reciprocal safety clearance
        if (module == ChatModule.Social && _socialDbOptions is not null)
        {
            await using var socialDb = new SocialDbContext(_socialDbOptions);
            var match = await socialDb.Database.SqlQuery<MatchPairRow>($"""
                SELECT first_profile_id AS "FirstProfileId", second_profile_id AS "SecondProfileId"
                FROM andril_social.social_matches
                WHERE id = {conversationId} AND state = 'active' AND revoked_at_utc IS NULL
                  AND (first_profile_id = {actor.ModuleProfileId} OR second_profile_id = {actor.ModuleProfileId})
                """).FirstOrDefaultAsync(cancellationToken);

            if (match is null)
            {
                return false;
            }

            var peerProfileId = match.FirstProfileId == actor.ModuleProfileId ? match.SecondProfileId : match.FirstProfileId;

            var safety1 = await socialDb.Database.SqlQuery<string>($"""
                SELECT decision AS "Value"
                FROM andril_social.social_safety_decision({actor.ModuleProfileId}, {peerProfileId})
                """).SingleOrDefaultAsync(cancellationToken);

            if (!string.Equals(safety1, "allowed", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var safety2 = await socialDb.Database.SqlQuery<string>($"""
                SELECT decision AS "Value"
                FROM andril_social.social_safety_decision({peerProfileId}, {actor.ModuleProfileId})
                """).SingleOrDefaultAsync(cancellationToken);

            return string.Equals(safety2, "allowed", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>
    /// Authorizes real-time call or signaling session for the current actor within an existing conversation.
    /// Strictly requires conversation-level authorization, genuine account standing, active participation,
    /// and verified open lifecycle state (closed groups deny calling/signaling).
    /// </summary>
    public Task<bool> AuthorizeCallSignalingAsync(
        ChatModule module,
        Guid conversationId,
        CancellationToken cancellationToken = default) =>
        AuthorizeCallOperationAsync(module, conversationId, "Signal", cancellationToken);

    private static readonly TimeSpan DefaultCleanupClaimLease = TimeSpan.FromSeconds(30);
    private static readonly ConditionalWeakTable<DevelopmentCallRepository, CleanupClaimRegistry> CleanupClaims = new();

    /// <summary>
    /// Authorizes and atomically claims trusted server-side cleanup for a terminated or failed call with pending cleanup.
    /// Strictly separated from participant authorization: cannot be invoked as an ordinary participant operation.
    /// Requires canonical <see cref="IServerExecutionAuthority"/>, existing call, exact module and conversation binding,
    /// terminal/failed state with pending cleanup, and atomic call-revision-bound claim without holding repository locks
    /// across asynchronous or external authority/provider calls.
    /// Missing canonical authority or HTTP claims-only fallback strictly denies.
    /// </summary>
    public Task<bool> AuthorizeServerCleanupAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        CancellationToken cancellationToken = default) =>
        ExecuteServerCleanupClaimOperationAsync(
            module,
            conversationId,
            callId,
            preflightCheck: (repository, version, nowUtc) =>
                !CleanupClaims.TryGetValue(repository, out var existingRegistry) ||
                !existingRegistry.IsClaimed(callId, version, nowUtc),
            commitAction: (repository, version, nowUtc) =>
                CleanupClaims.GetOrCreateValue(repository).TryClaim(callId, version, nowUtc, DefaultCleanupClaimLease),
            cancellationToken);

    /// <summary>
    /// Releases an active cleanup claim when downstream provider cleanup fails or is cancelled before completion,
    /// allowing authorized cleanup recovery without holding repository locks across async authority verification.
    /// </summary>
    public Task<bool> ReleaseServerCleanupClaimAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        CancellationToken cancellationToken = default) =>
        ExecuteServerCleanupClaimOperationAsync(
            module,
            conversationId,
            callId,
            preflightCheck: (repository, version, nowUtc) =>
                CleanupClaims.TryGetValue(repository, out var existingRegistry) &&
                existingRegistry.IsClaimed(callId, version, nowUtc),
            commitAction: (repository, version, _) =>
                CleanupClaims.TryGetValue(repository, out var registry) &&
                registry.Release(callId, version),
            cancellationToken);

    private async Task<bool> ExecuteServerCleanupClaimOperationAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        Func<DevelopmentCallRepository, long, DateTimeOffset, bool> preflightCheck,
        Func<DevelopmentCallRepository, long, DateTimeOffset, bool> commitAction,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!Enum.IsDefined(module) || conversationId == Guid.Empty || callId == Guid.Empty)
        {
            return false;
        }

        if (_callRepository is null || _serverAuthority is null)
        {
            return false;
        }

        // Phase 1: Snapshot eligibility under repository gate (in-memory only; never hold gate across async calls)
        CallSession? snapshot;
        await _callRepository.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!_callRepository.Calls.TryGetValue(callId, out snapshot) || snapshot is null)
            {
                return false;
            }

            if (!IsCleanupEligible(snapshot, module, conversationId) ||
                !preflightCheck(_callRepository, snapshot.Version, _clock.GetUtcNow()))
            {
                return false;
            }
        }
        finally
        {
            _callRepository.Gate.Release();
        }

        // Phase 2: Asynchronous canonical server execution authority verification (NO repository lock held)
        bool authorized;
        try
        {
            authorized = await _serverAuthority.VerifyServerExecutionAuthorityAsync(
                module,
                conversationId,
                callId,
                ServerExecutionOperations.Cleanup,
                snapshot.Version,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }

        if (!authorized)
        {
            return false;
        }

        // Phase 3: Atomically re-verify exact call revision and apply claim mutation under repository gate
        await _callRepository.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!_callRepository.Calls.TryGetValue(callId, out var current) || current is null)
            {
                return false;
            }

            if (!IsCleanupEligible(current, module, conversationId) || current.Version != snapshot.Version)
            {
                return false;
            }

            return commitAction(_callRepository, current.Version, _clock.GetUtcNow());
        }
        finally
        {
            _callRepository.Gate.Release();
        }
    }

    private static bool IsCleanupEligible(CallSession session, ChatModule module, Guid conversationId) =>
        session.Module == module &&
        session.ConversationId == conversationId &&
        session.Version > 0 &&
        (session.Terminal || session.Status == CallStatus.Failed) &&
        session.CleanupPending;

    private sealed class CleanupClaimRegistry
    {
        private readonly Dictionary<Guid, (long Version, DateTimeOffset ExpiresAtUtc)> _claims = new();

        public bool IsClaimed(Guid callId, long version, DateTimeOffset nowUtc) =>
            _claims.TryGetValue(callId, out var claim) &&
            claim.Version == version &&
            claim.ExpiresAtUtc > nowUtc;

        public bool TryClaim(Guid callId, long version, DateTimeOffset nowUtc, TimeSpan lease)
        {
            if (IsClaimed(callId, version, nowUtc))
            {
                return false;
            }

            _claims[callId] = (version, nowUtc.Add(lease));
            return true;
        }

        public bool Release(Guid callId, long version)
        {
            if (_claims.TryGetValue(callId, out var claim) && claim.Version == version)
            {
                _claims.Remove(callId);
                return true;
            }

            return false;
        }
    }

    private sealed class GroupStateRow
    {
        public bool IsActive { get; init; }
        public bool IsOpen { get; init; }
    }

    private sealed class MatchPairRow
    {
        public Guid FirstProfileId { get; init; }
        public Guid SecondProfileId { get; init; }
    }
}

/// <summary>
/// Service collection extensions for registering the communication authorization adapter.
/// </summary>
public static class CommunicationAuthorizationServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="CommunicationAuthorizationAdapter"/> as the implementation of <see cref="IChatAccessAuthorizer"/>.
    /// Registers fail-closed default canonical server grant authority alongside <see cref="HostServerExecutionAuthority"/>.
    /// </summary>
    public static IServiceCollection AddCommunicationAuthorizationAdapter(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IChatMatchAuthorizationVerifier, DenyAllChatMatchAuthorizationVerifier>();
        services.TryAddScoped<IServerExecutionGrantAuthority, UnavailableServerExecutionGrantAuthority>();
        services.TryAddScoped<IServerExecutionAuthority, HostServerExecutionAuthority>();
        services.TryAddScoped<IChatAccessAuthorizer>(provider =>
        {
            var currentUser = provider.GetRequiredService<ICurrentUser>();
            var profileService = provider.GetRequiredService<IPrivateProfileService>();
            var matchVerifier = provider.GetRequiredService<IChatMatchAuthorizationVerifier>();
            var accountsDb = provider.GetService<AccountsDbContext>();
            var socialDbOptions = provider.GetService<DbContextOptions<SocialDbContext>>();
            var groupsDbOptions = provider.GetService<DbContextOptions<GroupsDbContext>>();
            var clock = provider.GetService<TimeProvider>() ?? TimeProvider.System;
            var sessionReader = provider.GetService<IProviderCurrentSessionReader>();
            var httpContextAccessor = provider.GetService<IHttpContextAccessor>();
            var callRepository = provider.GetService<DevelopmentCallRepository>();
            var callAuthority = provider.GetService<ICallDevelopmentAuthority>();
            var serverAuthority = provider.GetService<IServerExecutionAuthority>();
            var hobbiesDbFactory = provider.GetService<IDbContextFactory<HobbiesCommunityDbContext>>();
            var hobbiesActorContext = provider.GetService<IGalleryActorContext>();
            var learningConnectionAccessReader = provider.GetService<ILearningConnectionAccessReader>();

            return new CommunicationAuthorizationAdapter(
                currentUser,
                profileService,
                matchVerifier,
                accountsDb,
                socialDbOptions,
                groupsDbOptions,
                clock,
                sessionReader,
                httpContextAccessor,
                callRepository,
                callAuthority,
                serverAuthority,
                hobbiesDbFactory,
                hobbiesActorContext,
                learningConnectionAccessReader);
        });
        return services;
    }
}

/// <summary>
/// Canonical server execution operation identifiers separated from user participant call operations.
/// </summary>
public static class ServerExecutionOperations
{
    public const string Cleanup = "Cleanup";
}

/// <summary>
/// Canonical server execution grant bound to an exact module, conversation, call, operation,
/// call revision, executor identity, and finite UTC validity/revocation window.
/// </summary>
public sealed record ServerExecutionGrant(
    Guid GrantId,
    ChatModule Module,
    Guid ConversationId,
    Guid CallId,
    string Operation,
    long ExpectedCallVersion,
    string ExecutorIdentity,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    bool IsActive,
    bool Revoked)
{
    public override string ToString() => nameof(ServerExecutionGrant);
}

/// <summary>
/// Authoritative trusted grant provider for non-user server execution operations (such as RTC room cleanup).
/// Must never derive authority from incoming HTTP user claims.
/// </summary>
public interface IServerExecutionGrantAuthority
{
    Task<ServerExecutionGrant?> ResolveGrantAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        string operation,
        long? expectedCallVersion,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Fail-closed default grant authority when no trusted server execution grant provider is configured.
/// </summary>
public sealed class UnavailableServerExecutionGrantAuthority : IServerExecutionGrantAuthority
{
    public Task<ServerExecutionGrant?> ResolveGrantAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        string operation,
        long? expectedCallVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<ServerExecutionGrant?>(null);
    }
}

/// <summary>
/// Authoritative contract for validating trusted server execution credentials during background or system-level tasks.
/// </summary>
public interface IServerExecutionAuthority
{
    Task<bool> VerifyServerExecutionAuthorityAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        CancellationToken cancellationToken = default);

    Task<bool> VerifyServerExecutionAuthorityAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        string operation,
        long callVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(operation, ServerExecutionOperations.Cleanup, StringComparison.Ordinal) ||
            callVersion <= 0)
        {
            return Task.FromResult(false);
        }

        return VerifyServerExecutionAuthorityAsync(module, conversationId, callId, cancellationToken);
    }
}

/// <summary>
/// Canonical concrete implementation of <see cref="IServerExecutionAuthority"/> backed by
/// <see cref="IServerExecutionGrantAuthority"/>.
/// HTTP user claims never grant server execution authority. Missing, expired, revoked,
/// or mismatched canonical grants fail closed.
/// </summary>
public sealed class HostServerExecutionAuthority : IServerExecutionAuthority
{
    private readonly IServerExecutionGrantAuthority _grantAuthority;
    private readonly TimeProvider _clock;

    public HostServerExecutionAuthority(
        IServerExecutionGrantAuthority? grantAuthority = null,
        TimeProvider? clock = null)
    {
        _grantAuthority = grantAuthority ?? new UnavailableServerExecutionGrantAuthority();
        _clock = clock ?? TimeProvider.System;
    }

    public Task<bool> VerifyServerExecutionAuthorityAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        CancellationToken cancellationToken = default) =>
        VerifyGrantCoreAsync(module, conversationId, callId, ServerExecutionOperations.Cleanup, expectedCallVersion: null, cancellationToken);

    public Task<bool> VerifyServerExecutionAuthorityAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        string operation,
        long callVersion,
        CancellationToken cancellationToken = default) =>
        callVersion <= 0
            ? Task.FromResult(false)
            : VerifyGrantCoreAsync(module, conversationId, callId, operation, callVersion, cancellationToken);

    private async Task<bool> VerifyGrantCoreAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        string operation,
        long? expectedCallVersion,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!Enum.IsDefined(module) ||
            conversationId == Guid.Empty ||
            callId == Guid.Empty ||
            !string.Equals(operation, ServerExecutionOperations.Cleanup, StringComparison.Ordinal))
        {
            return false;
        }

        ServerExecutionGrant? grant;
        try
        {
            grant = await _grantAuthority.ResolveGrantAsync(
                module,
                conversationId,
                callId,
                operation,
                expectedCallVersion,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }

        if (grant is null ||
            grant.GrantId == Guid.Empty ||
            grant.Module != module ||
            grant.ConversationId != conversationId ||
            grant.CallId != callId ||
            !string.Equals(grant.Operation, ServerExecutionOperations.Cleanup, StringComparison.Ordinal) ||
            grant.ExpectedCallVersion <= 0 ||
            (expectedCallVersion.HasValue && grant.ExpectedCallVersion != expectedCallVersion.Value) ||
            string.IsNullOrWhiteSpace(grant.ExecutorIdentity) ||
            grant.Revoked ||
            !grant.IsActive)
        {
            return false;
        }

        if (grant.IssuedAtUtc == default ||
            grant.ExpiresAtUtc == default ||
            grant.IssuedAtUtc.Offset != TimeSpan.Zero ||
            grant.ExpiresAtUtc.Offset != TimeSpan.Zero ||
            grant.ExpiresAtUtc <= grant.IssuedAtUtc)
        {
            return false;
        }

        var now = _clock.GetUtcNow();
        if (now < grant.IssuedAtUtc || now >= grant.ExpiresAtUtc)
        {
            return false;
        }

        return true;
    }
}
