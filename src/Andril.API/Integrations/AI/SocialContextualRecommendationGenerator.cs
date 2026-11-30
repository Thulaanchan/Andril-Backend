using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.AI.Providers;
using Andril.AI.Recommendations;
using Andril.Common.Accounts.Eligibility;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.API.Integrations.AI;

/// <summary>
/// Authoritative Social contextual recommendation generator (M5-112).
/// Enforces strict Social module isolation, adult age verification (18+),
/// profile ownership, canonical durable consent, relationship standing,
/// minimal authorized context, and approved provider dispatch with late-result suppression.
/// </summary>
public sealed class SocialContextualRecommendationGenerator : IAiContextualRecommendationGenerator
{
    private readonly DbContextOptions<AccountsDbContext> _accountsOptions;
    private readonly DbContextOptions<SocialDbContext> _socialOptions;
    private readonly IAiResponseProvider _responseProvider;
    private readonly IAiConversationRepository? _conversationRepository;

    public SocialContextualRecommendationGenerator(
        DbContextOptions<AccountsDbContext> accountsOptions,
        DbContextOptions<SocialDbContext> socialOptions,
        IAiResponseProvider responseProvider,
        IAiConversationRepository? conversationRepository = null)
    {
        _accountsOptions = accountsOptions ?? throw new ArgumentNullException(nameof(accountsOptions));
        _socialOptions = socialOptions ?? throw new ArgumentNullException(nameof(socialOptions));
        _responseProvider = responseProvider ?? throw new ArgumentNullException(nameof(responseProvider));
        _conversationRepository = conversationRepository;
    }

    public async Task<string> GenerateRecommendationAsync(
        AiModule module,
        AiAuthorizedActor actor,
        AiConsentPurpose purpose,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // 1. Strict Social module isolation
        if (module != AiModule.Social)
        {
            throw new UnauthorizedAccessException("Social contextual AI generator only permits AiModule.Social.");
        }

        if (actor is null || actor.Module != AiModule.Social || actor.UserId == Guid.Empty || actor.ModuleProfileId == Guid.Empty)
        {
            throw new UnauthorizedAccessException("Invalid or non-Social authorized actor.");
        }

        if (purpose is null || string.IsNullOrWhiteSpace(purpose.Id) || string.IsNullOrWhiteSpace(purpose.Version) || string.IsNullOrWhiteSpace(purpose.ScopeId))
        {
            throw new ArgumentException("A valid consent purpose with ID, version, and scope are required.", nameof(purpose));
        }

        // 2. Authoritative Account and Age Verification (18+)
        await using var accountsDb = new AccountsDbContext(_accountsOptions);
        var account = await accountsDb.Accounts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == actor.UserId, cancellationToken);
        if (account is null)
        {
            throw new UnauthorizedAccessException("Authoritative account standing verification failed.");
        }

        var ownerState = await accountsDb.Database.SqlQuery<string>($"""
            SELECT state AS "Value"
            FROM andril_identity.account_owner_states
            WHERE account_id = {actor.UserId}
            """).FirstOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(ownerState) || !string.Equals(ownerState, "Active", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Account is not in active standing.");
        }

        var demographics = await accountsDb.Demographics.AsNoTracking()
            .SingleOrDefaultAsync(d => d.AccountId == actor.UserId, cancellationToken);
        if (demographics is null)
        {
            throw new UnauthorizedAccessException("Authoritative account demographics missing.");
        }

        var age = AgeEligibilityPolicy.CalculateAge(demographics.DateOfBirth, DateOnly.FromDateTime(DateTime.UtcNow));
        if (age < 18)
        {
            throw new UnauthorizedAccessException("Contextual Social AI is restricted to verified adults (18+).");
        }

        // 3. Authoritative Social Profile, Safety Clearance, and Canonical Durable Consent
        await using var socialDb = new SocialDbContext(_socialOptions);

        // Verify profile ownership in andril_identity.private_module_profiles
        var profileOwned = await socialDb.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM andril_identity.private_module_profiles
                WHERE id = {actor.ModuleProfileId} AND account_id = {actor.UserId} AND module = 'social'
            ) AS "Value"
            """).SingleAsync(cancellationToken);

        if (!profileOwned)
        {
            throw new UnauthorizedAccessException("Actor does not own the specified Social profile.");
        }

        // Require explicit valid consent using canonical state, purpose version, and scope
        var consentState = await socialDb.Database.SqlQuery<int?>($"""
            SELECT state AS "Value"
            FROM andril_social_ai.consents
            WHERE account_id = {actor.UserId}
              AND profile_id = {actor.ModuleProfileId}
              AND module = 'social'
              AND purpose_id = {purpose.Id}
              AND purpose_version = {purpose.Version}
              AND scope_id = {purpose.ScopeId}
            ORDER BY offered_at_utc DESC
            LIMIT 1
            """).FirstOrDefaultAsync(cancellationToken);

        // Explicit valid consent requires canonical GrantedUnused (2) or Started (3)
        if (consentState is not ((int)AiConsentState.GrantedUnused or (int)AiConsentState.Started))
        {
            throw new UnauthorizedAccessException("Valid active contextual AI consent in canonical state is required.");
        }

        var safetyDecision = await socialDb.Database.SqlQuery<string>($"""
            SELECT decision AS "Value" FROM andril_social.social_safety_decision({actor.ModuleProfileId}, {actor.ModuleProfileId})
            """).SingleOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(safetyDecision) || !string.Equals(safetyDecision, "allowed", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Social safety standing check denied contextual generation or missing safety evidence.");
        }

        // 4. Authorized Conversation Evidence (if scoped to conversation)
        string? contextSummary = null;
        Guid? partnerProfileId = null;
        Guid? conversationId = null;

        if (purpose.ScopeId == "current-conversation")
        {
            if (_conversationRepository is null)
            {
                throw new UnauthorizedAccessException("Conversation repository authority required for conversation-scoped contextual generation.");
            }

            var conversations = await _conversationRepository.ListAsync(actor, limit: 1, cancellationToken);
            if (conversations is null || conversations.Count == 0 || conversations[0].ConversationId == Guid.Empty)
            {
                throw new UnauthorizedAccessException("No authorized active conversation found for contextual generation.");
            }

            var recentConversation = conversations[0];
            conversationId = recentConversation.ConversationId;

            // Reject missing or unmatched relationship evidence before retrieving conversation messages
            var match = await socialDb.Database.SqlQuery<MatchPairRow>($"""
                SELECT first_profile_id AS "FirstProfileId", second_profile_id AS "SecondProfileId"
                FROM andril_social.social_matches
                WHERE id = {conversationId.Value} AND state = 1 AND revoked_at_utc IS NULL
                  AND (first_profile_id = {actor.ModuleProfileId} OR second_profile_id = {actor.ModuleProfileId})
                """).FirstOrDefaultAsync(cancellationToken);

            if (match is null)
            {
                throw new UnauthorizedAccessException("Missing or unmatched relationship evidence for conversation context.");
            }

            var resolvedPartnerId = match.FirstProfileId == actor.ModuleProfileId
                ? match.SecondProfileId
                : match.FirstProfileId;

            if (resolvedPartnerId == Guid.Empty || resolvedPartnerId == actor.ModuleProfileId)
            {
                throw new UnauthorizedAccessException("Invalid conversation participant relationship.");
            }

            partnerProfileId = resolvedPartnerId;

            // Verify no active bidirectional block between participants
            var isBlocked = await socialDb.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM andril_social.social_profile_blocks
                    WHERE (blocker_profile_id = {actor.ModuleProfileId} AND blocked_profile_id = {resolvedPartnerId})
                       OR (blocker_profile_id = {resolvedPartnerId} AND blocked_profile_id = {actor.ModuleProfileId})
                ) AS "Value"
                """).SingleAsync(cancellationToken);

            if (isBlocked)
            {
                throw new UnauthorizedAccessException("Conversation participants have an active block relationship.");
            }

            // Verify partner reciprocal safety decision
            var partnerSafety = await socialDb.Database.SqlQuery<string>($"""
                SELECT decision AS "Value"
                FROM andril_social.social_safety_decision({actor.ModuleProfileId}, {resolvedPartnerId})
                """).SingleOrDefaultAsync(cancellationToken);

            if (string.IsNullOrWhiteSpace(partnerSafety) || !string.Equals(partnerSafety, "allowed", StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("Relationship safety clearance failed for the selected conversation context.");
            }

            var recentMessages = await _conversationRepository.ReadRecentMessagesAsync(actor, conversationId.Value, limit: 3, cancellationToken);
            if (recentMessages is not null && recentMessages.Count > 0)
            {
                var summaries = new List<string>();
                foreach (var msg in recentMessages)
                {
                    if (!string.IsNullOrWhiteSpace(msg.Text))
                    {
                        summaries.Add($"[{msg.Role}]: {msg.Text}");
                    }
                }
                if (summaries.Count > 0)
                {
                    contextSummary = string.Join(" | ", summaries);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 5. Approved Provider Dispatch Boundary
        var promptText = contextSummary is not null
            ? $"Contextual recommendation for purpose '{purpose.Id}' (version {purpose.Version}, scope '{purpose.ScopeId}') with authorized context: {contextSummary}"
            : $"Contextual recommendation for purpose '{purpose.Id}' (version {purpose.Version}, scope '{purpose.ScopeId}')";
        var prompt = new AiProviderPrompt(AiModule.Social, promptText);

        var response = await _responseProvider.GenerateAsync(prompt, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(response.Text))
        {
            throw new InvalidOperationException("AI response provider returned empty content.");
        }

        // 6. Post-Generation Revalidation and Late-Result Suppression
        // Revalidate durable consent was not withdrawn or invalidated during generation
        var postConsentState = await socialDb.Database.SqlQuery<int?>($"""
            SELECT state AS "Value"
            FROM andril_social_ai.consents
            WHERE account_id = {actor.UserId}
              AND profile_id = {actor.ModuleProfileId}
              AND module = 'social'
              AND purpose_id = {purpose.Id}
              AND purpose_version = {purpose.Version}
              AND scope_id = {purpose.ScopeId}
            ORDER BY offered_at_utc DESC
            LIMIT 1
            """).FirstOrDefaultAsync(cancellationToken);

        if (postConsentState is not ((int)AiConsentState.GrantedUnused or (int)AiConsentState.Started))
        {
            throw new UnauthorizedAccessException("Contextual AI consent was revoked or invalidated during generation; result withheld.");
        }

        // Revalidate account standing post-generation
        var postOwnerState = await accountsDb.Database.SqlQuery<string>($"""
            SELECT state AS "Value"
            FROM andril_identity.account_owner_states
            WHERE account_id = {actor.UserId}
            """).FirstOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(postOwnerState) || !string.Equals(postOwnerState, "Active", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Account standing changed during generation; result withheld.");
        }

        // Revalidate relationship standing if conversation scoped
        if (conversationId is not null && partnerProfileId is not null)
        {
            var matchStillActive = await socialDb.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM andril_social.social_matches
                    WHERE id = {conversationId.Value} AND state = 1 AND revoked_at_utc IS NULL
                      AND (first_profile_id = {actor.ModuleProfileId} OR second_profile_id = {actor.ModuleProfileId})
                ) AS "Value"
                """).SingleAsync(cancellationToken);

            if (!matchStillActive)
            {
                throw new UnauthorizedAccessException("Conversation relationship was terminated during generation; result withheld.");
            }
        }

        // Genuine safety moderation: revalidate self safety clearance post-generation
        var postSafetyDecision = await socialDb.Database.SqlQuery<string>($"""
            SELECT decision AS "Value" FROM andril_social.social_safety_decision({actor.ModuleProfileId}, {actor.ModuleProfileId})
            """).SingleOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(postSafetyDecision) || !string.Equals(postSafetyDecision, "allowed", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Generated response withheld by safety moderation policy.");
        }

        return response.Text;
    }

    private sealed class MatchPairRow
    {
        public Guid FirstProfileId { get; init; }
        public Guid SecondProfileId { get; init; }
    }
}
