using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Andril.Common.Accounts.Eligibility;
using Andril.Common.Accounts.Profiles;
using Andril.Communication.Calls.Development;
using Andril.Communication.Interfaces;
using Andril.Groups.Entities;
using Andril.Groups.Policies;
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
        IServerExecutionAuthority? serverAuthority = null)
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

            // Verify profile ownership in andril_identity.private_module_profiles
            var isOwnedProfile = await _accountsDb.Database.SqlQuery<bool>($"""
                SELECT EXISTS(
                    SELECT 1 FROM andril_identity.private_module_profiles
                    WHERE id = {profile.ProfileId} AND account_id = {account.Id} AND module = {moduleName}
                ) AS "Value"
                """).SingleAsync(cancellationToken);

            if (!isOwnedProfile)
            {
                return null;
            }

            // Durable M2 session & account standing check (fail closed on missing evidence or non-Active state)
            var ownerState = await _accountsDb.Database.SqlQuery<string>($"""
                SELECT state AS "Value"
                FROM andril_identity.account_owner_states
                WHERE account_id = {account.Id}
                """).FirstOrDefaultAsync(cancellationToken);

            if (string.IsNullOrWhiteSpace(ownerState) || !string.Equals(ownerState, "Active", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // Verify canonical M2 module lifecycle semantics (must be explicitly 'active')
            var moduleLifecycle = await _accountsDb.Database.SqlQuery<string>($"""
                SELECT state AS "Value"
                FROM andril_identity.account_module_lifecycles
                WHERE account_id = {account.Id} AND module = {moduleName}
                """).FirstOrDefaultAsync(cancellationToken);

            if (string.IsNullOrWhiteSpace(moduleLifecycle) || !string.Equals(moduleLifecycle, "active", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var demographics = await _accountsDb.Demographics.AsNoTracking()
                .Where(d => d.AccountId == account.Id)
                .Select(d => new { d.DateOfBirth })
                .FirstOrDefaultAsync(cancellationToken);

            if (demographics is null || demographics.DateOfBirth == default)
            {
                return null;
            }

            var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
            int callerAge = AgeEligibilityPolicy.CalculateAge(demographics.DateOfBirth, today);

            // 5. Module-specific communication authorization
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
                        WHERE id = {conversationId} AND state = 1 AND revoked_at_utc IS NULL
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
                }
            }
            else
            {
                // Learning (Classroom) / Hobbies (Club) group communication check
                if (_groupsDbOptions is null)
                {
                    return null;
                }

                var kind = module == ChatModule.Learning ? GroupKind.Classroom : GroupKind.Club;
                await using var groupsDb = new GroupsDbContext(_groupsDbOptions);
                var groupInfo = await groupsDb.Database.SqlQuery<GroupStateRow>($"""
                    SELECT is_active AS "IsActive", is_open AS "IsOpen"
                    FROM andril_groups.groups
                    WHERE id = {conversationId} AND module = {moduleName} AND kind = {(int)kind}
                    """).FirstOrDefaultAsync(cancellationToken);

                if (groupInfo is null || !groupInfo.IsActive)
                {
                    return null;
                }

                var isMember = await groupsDb.Database.SqlQuery<bool>($"""
                    SELECT EXISTS(
                        SELECT 1 FROM andril_groups.memberships
                        WHERE group_id = {conversationId} AND module = {moduleName}
                          AND profile_id = {profile.ProfileId} AND departed_at_utc IS NULL
                    ) AS "Value"
                    """).SingleAsync(cancellationToken);

                if (!isMember)
                {
                    return null;
                }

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

            // 6. Caller session freshness check
            if (!_currentUser.IsAuthenticated || _currentUser.UserId != subjectId)
            {
                return null;
            }

            return new ChatAuthorizedActor(subjectId, account.Id, profile.ProfileId, module, conversationId);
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

                // Verify profile ownership in andril_identity.private_module_profiles
                var isOwnedProfile = await _accountsDb.Database.SqlQuery<bool>($"""
                    SELECT EXISTS(
                        SELECT 1 FROM andril_identity.private_module_profiles
                        WHERE id = {profile.ProfileId} AND account_id = {account.Id} AND module = {moduleName}
                    ) AS "Value"
                    """).SingleAsync(cancellationToken);

                if (!isOwnedProfile)
                {
                    return ChatAuthorizationOutcome.Denied;
                }

                // Durable M2 session & account standing check (fail closed on missing evidence or non-Active state)
                var ownerState = await _accountsDb.Database.SqlQuery<string>($"""
                    SELECT state AS "Value"
                    FROM andril_identity.account_owner_states
                    WHERE account_id = {account.Id}
                    """).FirstOrDefaultAsync(cancellationToken);

                if (string.IsNullOrWhiteSpace(ownerState) || !string.Equals(ownerState, "Active", StringComparison.OrdinalIgnoreCase))
                {
                    return ChatAuthorizationOutcome.Denied;
                }

                // Verify canonical M2 module lifecycle semantics (must be explicitly 'active')
                var moduleLifecycle = await _accountsDb.Database.SqlQuery<string>($"""
                    SELECT state AS "Value"
                    FROM andril_identity.account_module_lifecycles
                    WHERE account_id = {account.Id} AND module = {moduleName}
                    """).FirstOrDefaultAsync(cancellationToken);

                if (string.IsNullOrWhiteSpace(moduleLifecycle) || !string.Equals(moduleLifecycle, "active", StringComparison.OrdinalIgnoreCase))
                {
                    return ChatAuthorizationOutcome.Denied;
                }

                if (request.Module == ChatModule.Social)
                {
                    var demographics = await _accountsDb.Demographics.AsNoTracking()
                        .Where(d => d.AccountId == account.Id)
                        .Select(d => new { d.DateOfBirth })
                        .FirstOrDefaultAsync(cancellationToken);

                    if (demographics is null || demographics.DateOfBirth == default)
                    {
                        return ChatAuthorizationOutcome.Denied;
                    }

                    var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
                    if (AgeEligibilityPolicy.CalculateAge(demographics.DateOfBirth, today) < GroupParticipationAuthorizationPolicy.SocialZoneMinimumAge)
                    {
                        return ChatAuthorizationOutcome.Denied;
                    }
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
                        WHERE id = {request.ConversationId.Value} AND state = 1 AND revoked_at_utc IS NULL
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
                WHERE id = {conversationId} AND state = 1 AND revoked_at_utc IS NULL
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

    /// <summary>
    /// Authorizes trusted server-side cleanup for a terminated or failed call with pending cleanup.
    /// Strictly separated from participant authorization (Task 71): cannot be invoked as an ordinary participant operation.
    /// Requires verified server cleanup authority, existing call, terminal/failed state, and active pending cleanup evidence.
    /// Missing, unauthenticated, or untrusted server evidence strictly denies. Missing HTTP context never establishes authority.
    /// Untrusted caller-supplied authority substitution is strictly prevented (F05).
    /// </summary>
    public async Task<bool> AuthorizeServerCleanupAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!Enum.IsDefined(module) || conversationId == Guid.Empty || callId == Guid.Empty)
        {
            return false;
        }

        if (_callRepository is null)
        {
            return false;
        }

        CallSession? callSession = null;
        await _callRepository.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!_callRepository.Calls.TryGetValue(callId, out callSession) || callSession is null)
            {
                return false;
            }
        }
        finally
        {
            _callRepository.Gate.Release();
        }

        // Enforce exact module and conversation binding
        if (callSession.ConversationId != conversationId || callSession.Module != module)
        {
            return false;
        }

        // Trusted server cleanup strictly requires terminal or failed state AND active pending cleanup
        if ((!callSession.Terminal && callSession.Status != CallStatus.Failed) || !callSession.CleanupPending)
        {
            return false;
        }

        // CleanupPending alone is insufficient: require genuine verified server execution authority
        // If a verified server execution authority is injected via DI, invoke it directly (preventing caller-supplied substitution)
        if (_serverAuthority is not null)
        {
            return await _serverAuthority.VerifyServerExecutionAuthorityAsync(module, conversationId, callId, cancellationToken);
        }

        // If invoked within an HTTP context, require authenticated caller with trusted server role/claim; deny ordinary end-user tokens
        if (_httpContextAccessor?.HttpContext is { } httpContext)
        {
            if (httpContext.User?.Identity?.IsAuthenticated != true)
            {
                return false;
            }

            var isServer = httpContext.User.HasClaim("scope", "server_cleanup") ||
                           httpContext.User.IsInRole("Server") ||
                           string.Equals(httpContext.User.FindFirst("authority")?.Value, "server", StringComparison.OrdinalIgnoreCase);

            return isServer;
        }

        // Missing HTTP context must NEVER establish trusted server authority; missing server evidence must deny
        return false;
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
    /// </summary>
    public static IServiceCollection AddCommunicationAuthorizationAdapter(this IServiceCollection services)
    {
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
                serverAuthority);
        });
        return services;
    }
}

/// <summary>
/// Authoritative contract for validating server execution credentials during background or system-level tasks.
/// </summary>
public interface IServerExecutionAuthority
{
    Task<bool> VerifyServerExecutionAuthorityAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Genuine concrete implementation of <see cref="IServerExecutionAuthority"/> bound to host context and trusted server claims (F05).
/// Prevents untrusted caller-supplied substitution by resolving authenticated host context and server scope.
/// </summary>
public sealed class HostServerExecutionAuthority : IServerExecutionAuthority
{
    private readonly IHttpContextAccessor? _httpContextAccessor;

    public HostServerExecutionAuthority(IHttpContextAccessor? httpContextAccessor = null)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public Task<bool> VerifyServerExecutionAuthorityAsync(
        ChatModule module,
        Guid conversationId,
        Guid callId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!Enum.IsDefined(module) || conversationId == Guid.Empty || callId == Guid.Empty)
        {
            return Task.FromResult(false);
        }

        if (_httpContextAccessor?.HttpContext is { } context)
        {
            if (context.User?.Identity?.IsAuthenticated != true)
            {
                return Task.FromResult(false);
            }

            var hasServerScope = context.User.HasClaim("scope", "server_cleanup") ||
                                 context.User.IsInRole("Server") ||
                                 string.Equals(context.User.FindFirst("authority")?.Value, "server", StringComparison.OrdinalIgnoreCase);

            return Task.FromResult(hasServerScope);
        }

        return Task.FromResult(false);
    }
}
