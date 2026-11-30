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
/// relationship and safety boundaries, minimal authorized context,
/// and approved provider dispatch with late-result suppression.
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

        if (purpose is null || string.IsNullOrWhiteSpace(purpose.Id) || string.IsNullOrWhiteSpace(purpose.ScopeId))
        {
            throw new ArgumentException("A valid consent purpose and scope are required.", nameof(purpose));
        }

        // 2. Authoritative Account and Age Verification (18+)
        await using var accountsDb = new AccountsDbContext(_accountsOptions);
        var account = await accountsDb.Accounts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == actor.UserId, cancellationToken);
        if (account is null)
        {
            throw new UnauthorizedAccessException("Authoritative account standing verification failed.");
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

        // 3. Authoritative Social Profile, Safety Clearance, and Durable Consent
        await using var socialDb = new SocialDbContext(_socialOptions);

        var consentState = await socialDb.Database.SqlQuery<int?>($"""
            SELECT state AS "Value"
            FROM andril_social_ai.consents
            WHERE account_id = {actor.UserId}
              AND profile_id = {actor.ModuleProfileId}
              AND purpose_id = {purpose.Id}
            ORDER BY offered_at_utc DESC
            LIMIT 1
            """).FirstOrDefaultAsync(cancellationToken);

        // State 4 = Declined, 5 = Revoked, 6 = Invalidated
        if (consentState is 4 or 5 or 6)
        {
            throw new UnauthorizedAccessException("Contextual AI consent has been declined, revoked, or invalidated.");
        }

        var safetyDecision = await socialDb.Database.SqlQuery<string>($"""
            SELECT decision AS "Value" FROM andril_social.social_safety_decision({actor.ModuleProfileId}, {actor.ModuleProfileId})
            """).SingleOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(safetyDecision) || safetyDecision != "allowed")
        {
            throw new UnauthorizedAccessException("Social safety standing check denied contextual generation or missing safety evidence.");
        }

        // 4. Authorized Conversation Evidence (if scoped to conversation)
        string? contextSummary = null;
        if (purpose.ScopeId == "current-conversation")
        {
            if (_conversationRepository is null)
            {
                throw new UnauthorizedAccessException("Conversation repository authority required for conversation-scoped contextual generation.");
            }

            var conversations = await _conversationRepository.ListAsync(actor, limit: 1, cancellationToken);
            if (conversations is not null && conversations.Count > 0)
            {
                var recentConversation = conversations[0];

                // Authoritative relationship standing check for direct conversation
                var match = await socialDb.Database.SqlQuery<MatchPairRow>($"""
                    SELECT first_profile_id AS "FirstProfileId", second_profile_id AS "SecondProfileId"
                    FROM andril_social.social_matches
                    WHERE id = {recentConversation.ConversationId} AND state = 1 AND revoked_at_utc IS NULL
                      AND (first_profile_id = {actor.ModuleProfileId} OR second_profile_id = {actor.ModuleProfileId})
                    """).FirstOrDefaultAsync(cancellationToken);

                if (match is not null)
                {
                    var partnerProfileId = match.FirstProfileId == actor.ModuleProfileId
                        ? match.SecondProfileId
                        : match.FirstProfileId;

                    var partnerSafety = await socialDb.Database.SqlQuery<string>($"""
                        SELECT decision AS "Value"
                        FROM andril_social.social_safety_decision({actor.ModuleProfileId}, {partnerProfileId})
                        """).SingleOrDefaultAsync(cancellationToken);

                    if (string.IsNullOrWhiteSpace(partnerSafety) || partnerSafety != "allowed")
                    {
                        throw new UnauthorizedAccessException("Relationship safety clearance failed for the selected conversation context.");
                    }
                }

                var recentMessages = await _conversationRepository.ReadRecentMessagesAsync(actor, recentConversation.ConversationId, limit: 3, cancellationToken);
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

        // Moderation: reject response if output exceeds permissible size boundaries
        if (response.Text.Length > 4000)
        {
            throw new InvalidOperationException("AI response exceeded permissible output length boundaries.");
        }

        return response.Text;
    }

    private sealed class MatchPairRow
    {
        public Guid FirstProfileId { get; init; }
        public Guid SecondProfileId { get; init; }
    }
}
