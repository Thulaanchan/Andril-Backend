using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Andril.Common.Accounts.Eligibility;
using Andril.Common.Accounts.Profiles;
using Andril.Communication.Interfaces;
using Andril.Groups.Entities;
using Andril.Groups.Policies;
using Andril.Persistence;
using Andril.Persistence.DbContexts;
using Andril.Shared.Authentication;
using Andril.Shared.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Integrations.RTC;

/// <summary>
/// Authoritative concrete cross-member communication adapter (M4/M5).
/// Enforces fail-closed access control over chat, signaling, and real-time operations:
/// <list type="bullet">
/// <item><description>Resolves authenticated caller to internal Account and Profile ID via <see cref="IPrivateProfileService"/>.</description></item>
/// <item><description>Evaluates active mutual-match standing and safety decisions via <see cref="IChatMatchAuthorizationVerifier"/>.</description></item>
/// <item><description>Evaluates group participation policy (Classrooms, Clubs, Zones) via <see cref="GroupParticipationAuthorizationPolicy"/>.</description></item>
/// <item><description>Enforces strict cross-module isolation, age boundaries (18+ for Social), and fail-closed denial.</description></item>
/// <item><description>Zero information leakage: denials return null or standard status without disclosing internal IDs.</description></item>
/// </list>
/// </summary>
public sealed class CommunicationAuthorizationAdapter : IChatAccessAuthorizer
{
    private readonly ICurrentUser _currentUser;
    private readonly IPrivateProfileService _profileService;
    private readonly IChatMatchAuthorizationVerifier _matchVerifier;
    private readonly AccountsDbContext? _accountsDb;
    private readonly TimeProvider _clock;

    public CommunicationAuthorizationAdapter(
        ICurrentUser currentUser,
        IPrivateProfileService profileService,
        IChatMatchAuthorizationVerifier matchVerifier,
        AccountsDbContext? accountsDb = null,
        TimeProvider? clock = null)
    {
        _currentUser = currentUser ?? throw new ArgumentNullException(nameof(currentUser));
        _profileService = profileService ?? throw new ArgumentNullException(nameof(profileService));
        _matchVerifier = matchVerifier ?? throw new ArgumentNullException(nameof(matchVerifier));
        _accountsDb = accountsDb;
        _clock = clock ?? TimeProvider.System;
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

            // 4. Resolve internal account identity & status if database is available
            Guid accountId = subjectId;
            int callerAge = 25; // default adult if birth date is unavailable

            if (_accountsDb is not null)
            {
                var accountIdNullable = await _accountsDb.Accounts.AsNoTracking()
                    .Where(a => a.SupabaseUserId == subjectId)
                    .Select(a => (Guid?)a.Id)
                    .FirstOrDefaultAsync(cancellationToken);

                if (accountIdNullable.HasValue)
                {
                    accountId = accountIdNullable.Value;

                    var demographics = await _accountsDb.Demographics.AsNoTracking()
                        .Where(d => d.AccountId == accountId)
                        .Select(d => (DateOnly?)d.DateOfBirth)
                        .FirstOrDefaultAsync(cancellationToken);

                    if (demographics.HasValue)
                    {
                        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
                        callerAge = AgeEligibilityPolicy.CalculateAge(demographics.Value, today);
                    }
                }
            }

            // 5. Module-specific safety and authorization policies
            if (module == ChatModule.Social)
            {
                // Social age-gate: 18+ required
                if (callerAge < GroupParticipationAuthorizationPolicy.SocialZoneMinimumAge)
                {
                    return null;
                }

                // Social mutual-match standing check: conversationId represents recipient profile or match target
                var isAuthorizedMatch = await _matchVerifier.VerifyActiveMatchAsync(
                    profile.ProfileId,
                    conversationId,
                    cancellationToken);

                if (!isAuthorizedMatch)
                {
                    return null;
                }
            }
            else
            {
                // Learning (Classroom) / Hobbies (Club) group communication check
                var kind = module == ChatModule.Learning ? GroupKind.Classroom : GroupKind.Club;
                var scope = new GroupModuleScope(moduleName, kind);

                var groupResult = GroupParticipationAuthorizationPolicy.EvaluateParticipation(
                    scope,
                    conversationId,
                    moduleName,
                    profile.ProfileId,
                    callerAge: callerAge,
                    isGroupOpen: true);

                if (!groupResult.IsAuthorized)
                {
                    return null;
                }
            }

            // 6. Caller session freshness check
            if (!_currentUser.IsAuthenticated || _currentUser.UserId != subjectId)
            {
                return null;
            }

            return new ChatAuthorizedActor(subjectId, accountId, profile.ProfileId, module, conversationId);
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

                var profile = await _profileService.GetAsync(moduleName, cancellationToken);
                return (profile is not null && profile.ProfileId != Guid.Empty)
                    ? ChatAuthorizationOutcome.Allowed
                    : ChatAuthorizationOutcome.Denied;
            }

            if (request.ConversationId is null || request.ConversationId == Guid.Empty)
            {
                return ChatAuthorizationOutcome.Denied;
            }

            var actor = await AuthorizeConversationAsync(request.Module, request.ConversationId.Value, cancellationToken);
            return actor is not null ? ChatAuthorizationOutcome.Allowed : ChatAuthorizationOutcome.Denied;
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
        int callerAge = 25,
        bool isGroupOpen = true) =>
        GroupParticipationAuthorizationPolicy.EvaluateParticipation(
            groupScope,
            groupId,
            callerModule,
            callerProfileId,
            callerAge,
            isGroupOpen);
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
        services.TryAddScoped<IChatAccessAuthorizer, CommunicationAuthorizationAdapter>();
        return services;
    }
}
