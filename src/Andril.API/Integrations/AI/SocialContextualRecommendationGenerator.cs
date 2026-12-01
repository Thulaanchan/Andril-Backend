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
    private readonly IAiContextualConsentRepository? _consentRepository;
    private readonly IAiProviderDispatchBoundary? _dispatchBoundary;
    private readonly IAiSafetyReviewGateway? _safetyGateway;

    public SocialContextualRecommendationGenerator(
        DbContextOptions<AccountsDbContext> accountsOptions,
        DbContextOptions<SocialDbContext> socialOptions,
        IAiResponseProvider responseProvider,
        IAiConversationRepository? conversationRepository = null,
        IAiContextualConsentRepository? consentRepository = null,
        IAiProviderDispatchBoundary? dispatchBoundary = null,
        IAiSafetyReviewGateway? safetyGateway = null)
    {
        _accountsOptions = accountsOptions ?? throw new ArgumentNullException(nameof(accountsOptions));
        _socialOptions = socialOptions ?? throw new ArgumentNullException(nameof(socialOptions));
        _responseProvider = responseProvider ?? throw new ArgumentNullException(nameof(responseProvider));
        _conversationRepository = conversationRepository;
        _consentRepository = consentRepository;
        _dispatchBoundary = dispatchBoundary;
        _safetyGateway = safetyGateway;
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

        // Canonical AI contextual consent repository authority is required (F01)
        if (_consentRepository is null)
        {
            throw new UnauthorizedAccessException("Canonical AI contextual consent repository authority is required.");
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

        if (socialDb.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
        {
            await socialDb.Database.OpenConnectionAsync(cancellationToken);
            await socialDb.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {account.SupabaseUserId.ToString()}, false),
                       set_config('andril.account', {actor.UserId.ToString()}, false),
                       set_config('andril.module', 'social', false);
                """, cancellationToken);
        }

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
        var consent = await socialDb.Database.SqlQuery<ConsentRecordRow>($"""
            SELECT operation_id AS "OperationId",
                   conversation_id AS "ConversationId",
                   revision AS "Revision",
                   granted_at_utc AS "GrantedAtUtc",
                   session_epoch AS "SessionEpoch",
                   module_epoch AS "ModuleEpoch"
            FROM andril_social_ai.consents
            WHERE account_id = {actor.UserId}
              AND profile_id = {actor.ModuleProfileId}
              AND module = 'social'
              AND purpose_id = {purpose.Id}
              AND purpose_version = {purpose.Version}
              AND scope_id = {purpose.ScopeId}
              AND state = {(int)AiConsentState.GrantedUnused}
            ORDER BY offered_at_utc DESC
            LIMIT 1
            """).FirstOrDefaultAsync(cancellationToken);

        // Explicit valid consent requires canonical GrantedUnused (2) state
        if (consent is null)
        {
            throw new UnauthorizedAccessException("Valid active contextual AI consent in canonical state is required.");
        }

        var now = DateTimeOffset.UtcNow;
        if (consent.GrantedAtUtc is not { } grantedAt || now < grantedAt || now >= AiContextualConsentPolicy.UnusedExpiresAt(grantedAt))
        {
            throw new UnauthorizedAccessException("Consent grant has expired or is outside valid canonical window.");
        }

        // Atomic single-use admission: transition GrantedUnused (2) -> Started (3) with unique attempt_id and exact revision matching
        var attemptId = Guid.NewGuid();
        var startedRevision = Guid.NewGuid();

        var rowsAdmitted = await socialDb.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_social_ai.consents
            SET state = {(int)AiConsentState.Started},
                started_at_utc = {now},
                attempt_id = {attemptId},
                revision = {startedRevision}
            WHERE operation_id = {consent.OperationId}
              AND state = {(int)AiConsentState.GrantedUnused}
              AND revision = {consent.Revision}
            """, cancellationToken);

        if (rowsAdmitted != 1)
        {
            throw new UnauthorizedAccessException("Concurrent consent admission or revision mismatch.");
        }

        var opRef = new AiOperationReference(actor, consent.ConversationId, consent.OperationId);
        var consentRef = new AiConsentReference(opRef, purpose, consent.SessionEpoch, consent.ModuleEpoch);
        var pendingRef = new AiConsentPendingReference(consentRef, startedRevision, attemptId);

        try
        {
            // Initial continuation verification under canonical consent repository inside protected terminal-state handling (F01, F02)
            var initialLifecycle = await _consentRepository.ReadLifecycleAsync(opRef, cancellationToken);
            if (initialLifecycle is null)
            {
                throw new UnauthorizedAccessException("Contextual AI consent lifecycle verification failed.");
            }

            var initialCheck = await _consentRepository.CheckPendingAsync(pendingRef, initialLifecycle, cancellationToken);
            if (initialCheck.Outcome != AiConsentOutcome.ContinuationVerified)
            {
                throw new UnauthorizedAccessException("Contextual AI consent continuation could not be verified.");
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

                var partnerReciprocalSafety = await socialDb.Database.SqlQuery<string>($"""
                    SELECT decision AS "Value"
                    FROM andril_social.social_safety_decision({resolvedPartnerId}, {actor.ModuleProfileId})
                    """).SingleOrDefaultAsync(cancellationToken);

                if (string.IsNullOrWhiteSpace(partnerReciprocalSafety) || !string.Equals(partnerReciprocalSafety, "allowed", StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnauthorizedAccessException("Reciprocal relationship safety clearance failed for the selected conversation context.");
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

            // 5. Approved Provider Dispatch Boundary & Content Moderation (F03)
            var promptText = contextSummary is not null
                ? $"Contextual recommendation for purpose '{purpose.Id}' (version {purpose.Version}, scope '{purpose.ScopeId}') with authorized context: {contextSummary}"
                : $"Contextual recommendation for purpose '{purpose.Id}' (version {purpose.Version}, scope '{purpose.ScopeId}')";
            var prompt = new AiProviderPrompt(AiModule.Social, promptText);

            // M6 Input Content Moderation
            if (_safetyGateway is not null)
            {
                var inputSubject = new AiSafetySubject(
                    new AiGenerationAttemptReference(opRef, attemptId),
                    conversationId ?? Guid.Empty,
                    startedRevision,
                    AiSafetyStage.UserInput,
                    purpose.Id);
                var inputDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(promptText)));
                var inputAssessment = await _safetyGateway.AssessAsync(new AiSafetyAssessmentRequest(inputSubject, promptText, inputDigest), cancellationToken);
                if (inputAssessment is null || inputAssessment.Outcome != AiSafetyOutcome.ClearedForFurtherChecks)
                {
                    throw new UnauthorizedAccessException("Input prompt was withheld by M6 content moderation safety assessment.");
                }
            }

            // M1 Execution Dispatch Boundary
            AiProviderResponse response;
            if (_dispatchBoundary is not null)
            {
                AiProviderResponse? generatedResponse = null;
                var dispatchBinding = new AiProviderDispatchBinding(actor, consent.OperationId, new AiAcknowledgementRevision(consent.OperationId, 1L));
                var receipt = await _dispatchBoundary.DispatchAsync(dispatchBinding, async ct =>
                {
                    generatedResponse = await _responseProvider.GenerateAsync(prompt, ct);
                }, cancellationToken);

                if (receipt.Outcome != AiProviderDispatchOutcome.Sent || generatedResponse is null || string.IsNullOrWhiteSpace(generatedResponse.Text))
                {
                    throw new InvalidOperationException("M1 provider dispatch boundary failed, was unavailable, or returned empty content.");
                }
                response = generatedResponse;
            }
            else
            {
                response = await _responseProvider.GenerateAsync(prompt, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(response.Text))
            {
                throw new InvalidOperationException("AI response provider returned empty content.");
            }

            // M6 Output Content Moderation
            if (_safetyGateway is not null)
            {
                var outputSubject = new AiSafetySubject(
                    new AiGenerationAttemptReference(opRef, attemptId),
                    conversationId ?? Guid.Empty,
                    startedRevision,
                    AiSafetyStage.AssistantOutput,
                    purpose.Id);
                var outputDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(response.Text)));
                var outputAssessment = await _safetyGateway.AssessAsync(new AiSafetyAssessmentRequest(outputSubject, response.Text, outputDigest), cancellationToken);
                if (outputAssessment is null || outputAssessment.Outcome != AiSafetyOutcome.ClearedForFurtherChecks)
                {
                    throw new UnauthorizedAccessException("Generated recommendation was withheld by M6 content moderation safety assessment.");
                }
            }

            // 6. Post-Generation Revalidation and Late-Result Suppression (F01, F02)
            // Revalidate durable consent was not withdrawn, revoked, or invalidated during generation
            var lifecycle = await _consentRepository.ReadLifecycleAsync(opRef, cancellationToken);
            if (lifecycle is null)
            {
                throw new UnauthorizedAccessException("Contextual AI consent lifecycle verification failed; result withheld.");
            }

            var checkResult = await _consentRepository.CheckPendingAsync(pendingRef, lifecycle, cancellationToken);
            if (checkResult.Outcome != AiConsentOutcome.ContinuationVerified)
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

            // Revalidate relationship standing, blocks, and reciprocal safety if conversation scoped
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

                var isBlockedPost = await socialDb.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (
                        SELECT 1 FROM andril_social.social_profile_blocks
                        WHERE (blocker_profile_id = {actor.ModuleProfileId} AND blocked_profile_id = {partnerProfileId.Value})
                           OR (blocker_profile_id = {partnerProfileId.Value} AND blocked_profile_id = {actor.ModuleProfileId})
                    ) AS "Value"
                    """).SingleAsync(cancellationToken);

                if (isBlockedPost)
                {
                    throw new UnauthorizedAccessException("Conversation participants entered an active block relationship during generation; result withheld.");
                }

                var postPartnerSafety = await socialDb.Database.SqlQuery<string>($"""
                    SELECT decision AS "Value"
                    FROM andril_social.social_safety_decision({actor.ModuleProfileId}, {partnerProfileId.Value})
                    """).SingleOrDefaultAsync(cancellationToken);

                if (string.IsNullOrWhiteSpace(postPartnerSafety) || !string.Equals(postPartnerSafety, "allowed", StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnauthorizedAccessException("Relationship safety standing changed during generation; result withheld.");
                }

                var postPartnerReciprocalSafety = await socialDb.Database.SqlQuery<string>($"""
                    SELECT decision AS "Value"
                    FROM andril_social.social_safety_decision({partnerProfileId.Value}, {actor.ModuleProfileId})
                    """).SingleOrDefaultAsync(cancellationToken);

                if (string.IsNullOrWhiteSpace(postPartnerReciprocalSafety) || !string.Equals(postPartnerReciprocalSafety, "allowed", StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnauthorizedAccessException("Reciprocal relationship safety standing changed during generation; result withheld.");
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

            // Task 65: Transition consent from Started (3) to Completed (7) upon successful generation
            // Strictly require successful atomic completion evidence (rows == 1) before result delivery
            var completedRevision = Guid.NewGuid();
            var completedRows = await socialDb.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE andril_social_ai.consents
                SET state = {(int)AiConsentState.Completed},
                    revision = {completedRevision}
                WHERE operation_id = {consent.OperationId}
                  AND state = {(int)AiConsentState.Started}
                  AND attempt_id = {attemptId}
                  AND revision = {startedRevision}
                """, cancellationToken);

            if (completedRows != 1)
            {
                throw new UnauthorizedAccessException("Consent completion could not be committed atomically; result withheld.");
            }

            return response.Text;
        }
        catch
        {
            // Task 67: On provider exception, cancellation, withdrawal or validation failure,
            // transition consent from Started (3) to Failed (8) if still in Started state
            try
            {
                var failedRevision = Guid.NewGuid();
                await socialDb.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE andril_social_ai.consents
                    SET state = {(int)AiConsentState.Failed},
                        revision = {failedRevision}
                    WHERE operation_id = {consent.OperationId}
                      AND state = {(int)AiConsentState.Started}
                      AND attempt_id = {attemptId}
                      AND revision = {startedRevision}
                    """, CancellationToken.None);
            }
            catch
            {
                // Preserve original exception
            }

            throw;
        }
    }

    private sealed class MatchPairRow
    {
        public Guid FirstProfileId { get; init; }
        public Guid SecondProfileId { get; init; }
    }

    private sealed class ConsentRecordRow
    {
        public Guid OperationId { get; init; }
        public Guid ConversationId { get; init; }
        public Guid Revision { get; init; }
        public DateTimeOffset? GrantedAtUtc { get; init; }
        public Guid SessionEpoch { get; init; }
        public Guid ModuleEpoch { get; init; }
    }
}
