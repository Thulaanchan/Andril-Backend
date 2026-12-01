using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
/// profile ownership, canonical durable consent admission/continuation/settlement,
/// M1 provider dispatch boundary, M2 privacy acknowledgement binding,
/// M6 input/output content moderation, and minimal 500-character context bounds.
/// </summary>
public sealed class SocialContextualRecommendationGenerator : IAiContextualRecommendationGenerator
{
    private const int MaxPromptAndContextLength = AiPrototypeLimits.MaxOutputTokens;

    private readonly DbContextOptions<AccountsDbContext> _accountsOptions;
    private readonly DbContextOptions<SocialDbContext> _socialOptions;
    private readonly IAiResponseProvider _responseProvider;
    private readonly IAiConversationRepository? _conversationRepository;
    private readonly IAiContextualConsentRepository? _consentRepository;
    private readonly IAiProviderDispatchBoundary? _dispatchBoundary;
    private readonly IAiSafetyReviewGateway? _safetyGateway;
    private readonly IAiPrivacyAcknowledgementRepository? _acknowledgementRepository;

    public SocialContextualRecommendationGenerator(
        DbContextOptions<AccountsDbContext> accountsOptions,
        DbContextOptions<SocialDbContext> socialOptions,
        IAiResponseProvider responseProvider,
        IAiConversationRepository? conversationRepository = null,
        IAiContextualConsentRepository? consentRepository = null,
        IAiProviderDispatchBoundary? dispatchBoundary = null,
        IAiSafetyReviewGateway? safetyGateway = null,
        IAiPrivacyAcknowledgementRepository? acknowledgementRepository = null)
    {
        _accountsOptions = accountsOptions ?? throw new ArgumentNullException(nameof(accountsOptions));
        _socialOptions = socialOptions ?? throw new ArgumentNullException(nameof(socialOptions));
        _responseProvider = responseProvider ?? throw new ArgumentNullException(nameof(responseProvider));
        _conversationRepository = conversationRepository;
        _consentRepository = consentRepository;
        _dispatchBoundary = dispatchBoundary;
        _safetyGateway = safetyGateway;
        _acknowledgementRepository = acknowledgementRepository;
    }

    /// <summary>
    /// Canonical generation entry point bound to an already-admitted <see cref="AiConsentPendingReference"/>.
    /// </summary>
    public async Task<string> GenerateRecommendationAsync(
        AiModule module,
        AiAuthorizedActor actor,
        AiConsentPendingReference pendingConsent,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(pendingConsent);

        ValidateRequiredBoundaries(module, actor, pendingConsent.Reference.Purpose);

        if (!AiContextualConsentPolicy.ValidReference(pendingConsent.Reference) ||
            pendingConsent.Reference.Operation.Actor != actor ||
            pendingConsent.ConsentRevision == Guid.Empty ||
            pendingConsent.AttemptId == Guid.Empty)
        {
            throw new UnauthorizedAccessException("Valid actor-bound canonical pending consent reference is required.");
        }

        await using var accountsDb = new AccountsDbContext(_accountsOptions);
        await using var socialDb = new SocialDbContext(_socialOptions);

        await VerifyActorAndStandingAsync(accountsDb, socialDb, actor, cancellationToken);

        var scopedConversationId = pendingConsent.Reference.Purpose.ScopeId == "current-conversation"
            ? pendingConsent.Reference.Operation.ConversationId
            : (Guid?)null;

        return await ExecuteAdmittedRecommendationAsync(
            accountsDb,
            socialDb,
            actor,
            pendingConsent,
            scopedConversationId,
            cancellationToken);
    }

    /// <summary>
    /// Transitional bridge only while integration tests migrate to canonical pending-consent admission.
    /// Fails closed unless all mandatory canonical boundaries are configured and an active single-use grant is atomically admitted.
    /// </summary>
    [Obsolete("Use GenerateRecommendationAsync(AiModule, AiAuthorizedActor, AiConsentPendingReference, CancellationToken).")]
    public async Task<string> GenerateRecommendationAsync(
        AiModule module,
        AiAuthorizedActor actor,
        AiConsentPurpose purpose,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateRequiredBoundaries(module, actor, purpose);

        await using var accountsDb = new AccountsDbContext(_accountsOptions);
        await using var socialDb = new SocialDbContext(_socialOptions);

        await VerifyActorAndStandingAsync(accountsDb, socialDb, actor, cancellationToken);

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

        if (consent is null)
        {
            throw new UnauthorizedAccessException("Valid active contextual AI consent in canonical state is required.");
        }

        var now = DateTimeOffset.UtcNow;
        if (consent.GrantedAtUtc is not { } grantedAt || now < grantedAt || now >= AiContextualConsentPolicy.UnusedExpiresAt(grantedAt))
        {
            throw new UnauthorizedAccessException("Consent grant has expired or is outside valid canonical window.");
        }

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

        Guid? scopedConversationId = null;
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

            scopedConversationId = conversations[0].ConversationId;
        }

        return await ExecuteAdmittedRecommendationAsync(
            accountsDb,
            socialDb,
            actor,
            pendingRef,
            scopedConversationId,
            cancellationToken);
    }

    private void ValidateRequiredBoundaries(AiModule module, AiAuthorizedActor actor, AiConsentPurpose purpose)
    {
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

        if (_consentRepository is null)
        {
            throw new UnauthorizedAccessException("Canonical AI contextual consent repository authority is required.");
        }

        if (_dispatchBoundary is null)
        {
            throw new UnauthorizedAccessException("Approved M1 provider dispatch boundary authority is required.");
        }

        if (_safetyGateway is null)
        {
            throw new UnauthorizedAccessException("Approved M6 content moderation safety gateway authority is required.");
        }
    }

    private static async Task VerifyActorAndStandingAsync(
        AccountsDbContext accountsDb,
        SocialDbContext socialDb,
        AiAuthorizedActor actor,
        CancellationToken cancellationToken)
    {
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

        if (socialDb.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
        {
            await socialDb.Database.OpenConnectionAsync(cancellationToken);
            await socialDb.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {account.SupabaseUserId.ToString()}, false),
                       set_config('andril.account', {actor.UserId.ToString()}, false),
                       set_config('andril.module', 'social', false);
                """, cancellationToken);
        }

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
    }

    private async Task<string> ExecuteAdmittedRecommendationAsync(
        AccountsDbContext accountsDb,
        SocialDbContext socialDb,
        AiAuthorizedActor actor,
        AiConsentPendingReference pendingRef,
        Guid? scopedConversationId,
        CancellationToken cancellationToken)
    {
        var opRef = pendingRef.Reference.Operation;
        var purpose = pendingRef.Reference.Purpose;
        AiConsentLifecycle? initialLifecycle = null;

        try
        {
            // Initial continuation verification must occur inside protected terminal-state handling (F02)
            initialLifecycle = await _consentRepository!.ReadLifecycleAsync(opRef, cancellationToken);
            if (initialLifecycle is null)
            {
                throw new UnauthorizedAccessException("Contextual AI consent lifecycle verification failed.");
            }

            var initialCheck = await _consentRepository.CheckPendingAsync(pendingRef, initialLifecycle, cancellationToken);
            if (initialCheck.Outcome != AiConsentOutcome.ContinuationVerified)
            {
                throw new UnauthorizedAccessException("Contextual AI consent continuation could not be verified.");
            }

            await VerifySelfSafetyDecisionAsync(socialDb, actor.ModuleProfileId, "Social safety standing check denied contextual generation or missing safety evidence.", cancellationToken);

            // Minimal bounded conversation context when purpose is conversation-scoped
            string? contextSummary = null;
            Guid? partnerProfileId = null;
            Guid? conversationId = scopedConversationId;

            if (purpose.ScopeId == "current-conversation")
            {
                if (_conversationRepository is null || conversationId is null || conversationId.Value == Guid.Empty)
                {
                    throw new UnauthorizedAccessException("Conversation repository authority and conversation identifier are required.");
                }

                partnerProfileId = await VerifyConversationStandingAsync(socialDb, actor.ModuleProfileId, conversationId.Value, expectedPartnerId: null, cancellationToken);

                var recentMessages = await _conversationRepository.ReadRecentMessagesAsync(actor, conversationId.Value, limit: 3, cancellationToken);
                if (recentMessages is { Count: > 0 })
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
                        contextSummary = TruncateText(string.Join(" | ", summaries), MaxPromptAndContextLength);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            var promptText = BuildBoundedPrompt(purpose, contextSummary);
            var prompt = new AiProviderPrompt(AiModule.Social, promptText);
            var messageSubjectId = conversationId ?? Guid.Empty;

            // M6 Input Content Moderation (F03)
            await AssessContentSafetyAsync(
                opRef,
                pendingRef.AttemptId,
                pendingRef.ConsentRevision,
                messageSubjectId,
                AiSafetyStage.UserInput,
                purpose.Id,
                promptText,
                "Input prompt was withheld by M6 content moderation safety assessment.",
                cancellationToken);

            // M2 Acknowledgement Binding + M1 Provider Execution Dispatch Boundary (F03)
            var ackRevision = await ResolveAcknowledgementRevisionAsync(actor, opRef.OperationId, cancellationToken);
            AiProviderResponse? generatedResponse = null;
            var dispatchBinding = new AiProviderDispatchBinding(actor, opRef.OperationId, ackRevision);
            var receipt = await _dispatchBoundary!.DispatchAsync(dispatchBinding, async ct =>
            {
                generatedResponse = await _responseProvider.GenerateAsync(prompt, ct);
            }, cancellationToken);

            if (receipt.Outcome != AiProviderDispatchOutcome.Sent || generatedResponse is null || string.IsNullOrWhiteSpace(generatedResponse.Text))
            {
                throw new InvalidOperationException("M1 provider dispatch boundary failed, was unavailable, or returned empty content.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            // M6 Output Content Moderation (F03)
            await AssessContentSafetyAsync(
                opRef,
                pendingRef.AttemptId,
                pendingRef.ConsentRevision,
                messageSubjectId,
                AiSafetyStage.AssistantOutput,
                purpose.Id,
                generatedResponse.Text,
                "Generated recommendation was withheld by M6 content moderation safety assessment.",
                cancellationToken);

            // Post-Generation Revalidation and Late-Result Suppression (F01, F02)
            var postLifecycle = await _consentRepository.ReadLifecycleAsync(opRef, cancellationToken);
            if (postLifecycle is null)
            {
                throw new UnauthorizedAccessException("Contextual AI consent lifecycle verification failed; result withheld.");
            }

            var checkResult = await _consentRepository.CheckPendingAsync(pendingRef, postLifecycle, cancellationToken);
            if (checkResult.Outcome != AiConsentOutcome.ContinuationVerified)
            {
                throw new UnauthorizedAccessException("Contextual AI consent was revoked or invalidated during generation; result withheld.");
            }

            var postOwnerState = await accountsDb.Database.SqlQuery<string>($"""
                SELECT state AS "Value"
                FROM andril_identity.account_owner_states
                WHERE account_id = {actor.UserId}
                """).FirstOrDefaultAsync(cancellationToken);

            if (string.IsNullOrWhiteSpace(postOwnerState) || !string.Equals(postOwnerState, "Active", StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("Account standing changed during generation; result withheld.");
            }

            if (conversationId is not null && partnerProfileId is not null)
            {
                await VerifyConversationStandingAsync(socialDb, actor.ModuleProfileId, conversationId.Value, partnerProfileId.Value, cancellationToken);
            }

            await VerifySelfSafetyDecisionAsync(socialDb, actor.ModuleProfileId, "Generated response withheld by safety moderation policy.", cancellationToken);

            // Canonical attempt completion (F01, F02)
            var completedResult = await _consentRepository.CompleteAttemptAsync(pendingRef, postLifecycle, cancellationToken);
            if (completedResult.Outcome != AiConsentOutcome.Completed)
            {
                throw new UnauthorizedAccessException("Consent completion could not be committed atomically; result withheld.");
            }

            return generatedResponse.Text;
        }
        catch
        {
            await TryFailConsentAttemptAsync(opRef, pendingRef, initialLifecycle);
            throw;
        }
    }

    private async Task<AiAcknowledgementRevision> ResolveAcknowledgementRevisionAsync(
        AiAuthorizedActor actor,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        if (_acknowledgementRepository is null)
        {
            return new AiAcknowledgementRevision(operationId, 1L);
        }

        var ackResult = await _acknowledgementRepository.ReadAsync(actor, cancellationToken);
        if (ackResult.Outcome != AiAcknowledgementOutcome.Available ||
            ackResult.State is not { Acknowledged: true } state ||
            string.IsNullOrWhiteSpace(state.PolicyVersion) ||
            state.Revision.Generation == Guid.Empty ||
            state.Revision.Version <= 0)
        {
            throw new UnauthorizedAccessException("Verified M2 privacy acknowledgement evidence is required before AI provider dispatch.");
        }

        return state.Revision;
    }

    private async Task AssessContentSafetyAsync(
        AiOperationReference opRef,
        Guid attemptId,
        Guid revision,
        Guid messageSubjectId,
        AiSafetyStage stage,
        string requestFingerprint,
        string text,
        string denialMessage,
        CancellationToken cancellationToken)
    {
        var subject = new AiSafetySubject(
            new AiGenerationAttemptReference(opRef, attemptId),
            messageSubjectId,
            revision,
            stage,
            requestFingerprint);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { Subject = subject, Text = text }))));
        var assessment = await _safetyGateway!.AssessAsync(new AiSafetyAssessmentRequest(subject, text, digest), cancellationToken);
        if (assessment is null ||
            assessment.Subject != subject ||
            assessment.ContentDigest != digest ||
            assessment.AssessmentId == Guid.Empty ||
            assessment.Outcome != AiSafetyOutcome.ClearedForFurtherChecks)
        {
            throw new UnauthorizedAccessException(denialMessage);
        }
    }

    private static async Task<Guid> VerifyConversationStandingAsync(
        SocialDbContext socialDb,
        Guid actorProfileId,
        Guid conversationId,
        Guid? expectedPartnerId,
        CancellationToken cancellationToken)
    {
        var match = await socialDb.Database.SqlQuery<MatchPairRow>($"""
            SELECT first_profile_id AS "FirstProfileId", second_profile_id AS "SecondProfileId"
            FROM andril_social.social_matches
            WHERE id = {conversationId} AND state = 'active' AND revoked_at_utc IS NULL
              AND (first_profile_id = {actorProfileId} OR second_profile_id = {actorProfileId})
            """).FirstOrDefaultAsync(cancellationToken);

        if (match is null)
        {
            throw new UnauthorizedAccessException("Missing or unmatched relationship evidence for conversation context.");
        }

        var partnerId = match.FirstProfileId == actorProfileId
            ? match.SecondProfileId
            : match.FirstProfileId;

        if (partnerId == Guid.Empty || partnerId == actorProfileId ||
            (expectedPartnerId is not null && partnerId != expectedPartnerId.Value))
        {
            throw new UnauthorizedAccessException("Invalid conversation participant relationship.");
        }

        var isBlocked = await socialDb.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM andril_social.social_profile_blocks
                WHERE (blocker_profile_id = {actorProfileId} AND blocked_profile_id = {partnerId})
                   OR (blocker_profile_id = {partnerId} AND blocked_profile_id = {actorProfileId})
            ) AS "Value"
            """).SingleAsync(cancellationToken);

        if (isBlocked)
        {
            throw new UnauthorizedAccessException("Conversation participants have an active block relationship.");
        }

        var partnerSafety = await socialDb.Database.SqlQuery<string>($"""
            SELECT decision AS "Value"
            FROM andril_social.social_safety_decision({actorProfileId}, {partnerId})
            """).SingleOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(partnerSafety) || !string.Equals(partnerSafety, "allowed", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Relationship safety clearance failed for the selected conversation context.");
        }

        var reciprocalSafety = await socialDb.Database.SqlQuery<string>($"""
            SELECT decision AS "Value"
            FROM andril_social.social_safety_decision({partnerId}, {actorProfileId})
            """).SingleOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(reciprocalSafety) || !string.Equals(reciprocalSafety, "allowed", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Reciprocal relationship safety clearance failed for the selected conversation context.");
        }

        return partnerId;
    }

    private static async Task VerifySelfSafetyDecisionAsync(
        SocialDbContext socialDb,
        Guid profileId,
        string denialMessage,
        CancellationToken cancellationToken)
    {
        var decision = await socialDb.Database.SqlQuery<string>($"""
            SELECT decision AS "Value" FROM andril_social.social_safety_decision({profileId}, {profileId})
            """).SingleOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(decision) || !string.Equals(decision, "allowed", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException(denialMessage);
        }
    }

    private async Task TryFailConsentAttemptAsync(
        AiOperationReference opRef,
        AiConsentPendingReference pendingRef,
        AiConsentLifecycle? initialLifecycle)
    {
        try
        {
            var lifecycle = await _consentRepository!.ReadLifecycleAsync(opRef, CancellationToken.None) ?? initialLifecycle;
            if (lifecycle is null)
            {
                return;
            }

            await _consentRepository.FailAttemptAsync(pendingRef, lifecycle, CancellationToken.None);
        }
        catch
        {
            // Preserve original exception while FailAttemptAsync preserves Revoked/terminal state
        }
    }

    private static string BuildBoundedPrompt(AiConsentPurpose purpose, string? contextSummary)
    {
        var basePrompt = $"Contextual recommendation for purpose '{purpose.Id}' (version {purpose.Version}, scope '{purpose.ScopeId}')";
        if (string.IsNullOrEmpty(contextSummary))
        {
            return TruncateText(basePrompt, MaxPromptAndContextLength);
        }

        var combined = $"{basePrompt} with authorized context: {contextSummary}";
        return TruncateText(combined, MaxPromptAndContextLength);
    }

    private static string TruncateText(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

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
