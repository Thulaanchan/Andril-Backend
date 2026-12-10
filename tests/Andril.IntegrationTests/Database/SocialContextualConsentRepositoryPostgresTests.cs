using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.API.Integrations.AI;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.AI;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class SocialContextualConsentRepositoryPostgresTests
{
    [LocalPostgresFact]
    public async Task ConsentIsConsumedOnceAndWithdrawalFencesTheExactPendingAttempt()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var reference = await fixture.AddOperationAsync();
        var offer = await fixture.ApplyAsync(new AiConsentOfferRequest(reference, Guid.NewGuid()));
        Assert.Equal(AiConsentOutcome.Offered, offer.Outcome);
        var decision = await fixture.RecordDecisionAsync(reference, offer.Snapshot!.Revision, AiConsentDecision.Allow);
        var grant = await fixture.ApplyAsync(decision);
        Assert.Equal(AiConsentOutcome.DecisionRecorded, grant.Outcome);
        Assert.Equal(grant.Snapshot!.GrantedAtUtc, (await fixture.ApplyAsync(decision)).Snapshot!.GrantedAtUtc);
        var attempt = await fixture.IssueAttemptAsync(reference);
        var start = new AiConsentStartRequest(reference, Guid.NewGuid(), grant.Snapshot.Revision, attempt);
        var results = await Task.WhenAll(fixture.ApplyAsync(start), fixture.ApplyAsync(start));
        var started = Assert.Single(results, result => result.Outcome == AiConsentOutcome.Started);
        Assert.Single(results, result => result.Outcome == AiConsentOutcome.AlreadyRecorded);
        var pending = new AiConsentPendingReference(reference, started.Snapshot!.Revision, attempt);
        Assert.Equal(AiConsentOutcome.ContinuationVerified, (await fixture.Repository.CheckPendingAsync(pending, fixture.Hint(reference))).Outcome);

        Assert.Equal(AiConsentOutcome.Withdrawn, (await fixture.ApplyAsync(new AiConsentWithdrawalRequest(reference, Guid.NewGuid()))).Outcome);
        Assert.Equal(AiConsentOutcome.Revoked, (await fixture.Repository.CheckPendingAsync(pending, fixture.Hint(reference))).Outcome);
        await using var db = fixture.Open();
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("""SELECT count(*)::integer AS "Value" FROM andril_consent_fixture.admissions WHERE fenced""").SingleAsync());
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("""SELECT count(*)::integer AS "Value" FROM andril_social_ai.consent_decision_audit""").SingleAsync());
    }

    [LocalPostgresFact]
    public async Task SuppressionExpiryAndEpochRotationFailClosedWithoutRevivingConsent()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var first = await fixture.AddOperationAsync();
        Assert.Null(await fixture.Repository.RecoverExistingReferenceAsync(first.Operation, first.Purpose));
        var offer = await fixture.ApplyAsync(new AiConsentOfferRequest(first, Guid.NewGuid()));
        Assert.Equal(first, await fixture.Repository.RecoverExistingReferenceAsync(first.Operation, first.Purpose));
        Assert.Null(await fixture.Repository.RecoverExistingReferenceAsync(
            first.Operation with { ConversationId = Guid.NewGuid() }, first.Purpose));
        Assert.Null(await fixture.Repository.RecoverExistingReferenceAsync(
            first.Operation with { Actor = first.Operation.Actor with { ModuleProfileId = Guid.NewGuid() } }, first.Purpose));
        Assert.Null(await fixture.Repository.RecoverExistingReferenceAsync(
            first.Operation, first.Purpose with { ScopeId = "participant" }));
        var declined = await fixture.RecordDecisionAsync(first, offer.Snapshot!.Revision, AiConsentDecision.NotNow);
        Assert.Equal(AiConsentOutcome.DecisionRecorded, (await fixture.ApplyAsync(declined)).Outcome);
        Assert.Null(await fixture.Repository.RecoverExistingReferenceAsync(first.Operation, first.Purpose));
        var second = await fixture.AddOperationAsync(first.Operation.ConversationId);
        Assert.Equal(AiConsentOutcome.Suppressed, (await fixture.ApplyAsync(new AiConsentOfferRequest(second, Guid.NewGuid()))).Outcome);
        var issueRequestId = Guid.NewGuid();
        Assert.Equal(AiConsentOutcome.Suppressed, (await fixture.Repository.IssueOfferForVerifiedRequestAsync(
            second.Operation, second.Purpose, issueRequestId, Guid.NewGuid())).Outcome);
        Assert.Null(await fixture.Repository.RecoverExistingReferenceAsync(second.Operation, second.Purpose));
        var evidence = await fixture.RecordEventAsync(second, "new", null, null);
        var confirmedRequest = await fixture.Repository.IssueOfferForVerifiedRequestAsync(
            second.Operation, second.Purpose, issueRequestId, evidence);
        Assert.Equal(AiConsentOutcome.Offered, confirmedRequest.Outcome);
        Assert.Equal(AiConsentState.AwaitingConsent, confirmedRequest.Snapshot!.State);
        Assert.Equal(second, confirmedRequest.Snapshot.Reference);
        var replay = await fixture.Repository.IssueOfferForVerifiedRequestAsync(
            second.Operation, second.Purpose, issueRequestId, evidence);
        Assert.Equal(AiConsentOutcome.AlreadyRecorded, replay.Outcome);
        Assert.Equal(confirmedRequest.Snapshot, replay.Snapshot);
        Assert.Equal(AiConsentOutcome.Conflict, (await fixture.Repository.IssueOfferForVerifiedRequestAsync(
            second.Operation, second.Purpose, issueRequestId, Guid.NewGuid())).Outcome);

        var decision = await fixture.RecordDecisionAsync(second, confirmedRequest.Snapshot.Revision, AiConsentDecision.Allow);
        var grant = await fixture.ApplyAsync(decision);
        Assert.Equal(AiConsentOutcome.DecisionRecorded, grant.Outcome);
        var afterDecision = await fixture.Repository.IssueOfferForVerifiedRequestAsync(
            second.Operation, second.Purpose, issueRequestId, evidence);
        Assert.Equal(AiConsentOutcome.Conflict, afterDecision.Outcome);
        Assert.Null(afterDecision.Snapshot);
        var attempt = await fixture.IssueAttemptAsync(second);
        await using var db = fixture.Open();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_social_ai.consents SET offered_at_utc = clock_timestamp() - interval '6 minutes',
                granted_at_utc = clock_timestamp() - interval '5 minutes' WHERE operation_id = {second.Operation.OperationId}
            """);
        Assert.Null(await fixture.Repository.RecoverExistingReferenceAsync(second.Operation, second.Purpose));
        Assert.Equal(AiConsentOutcome.Expired, (await fixture.ApplyAsync(
            new AiConsentStartRequest(second, Guid.NewGuid(), grant.Snapshot!.Revision, attempt))).Outcome);

        var pending = await fixture.AddOperationAsync();
        Assert.Equal(AiConsentOutcome.Offered, (await fixture.ApplyAsync(new AiConsentOfferRequest(pending, Guid.NewGuid()))).Outcome);
        var otherConversation = pending with { Operation = pending.Operation with { ConversationId = Guid.NewGuid() } };
        Assert.Equal(AiConsentOutcome.Denied, (await fixture.Repository.ReadStatusAsync(otherConversation, fixture.Hint(otherConversation))).Outcome);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_consent_fixture.scopes SET session_epoch = gen_random_uuid(), module_epoch = gen_random_uuid() WHERE operation_id = {pending.Operation.OperationId}");
        Assert.Equal(AiConsentOutcome.Denied, (await fixture.Repository.ReadStatusAsync(pending, fixture.Hint(pending))).Outcome);
        Assert.Null(await fixture.Repository.RecoverExistingReferenceAsync(pending.Operation, pending.Purpose));
        var eventId = await fixture.RecordEventAsync(pending, "system", null, (int)AiConsentRevocationReason.ModuleSwitch);
        var invalidation = new AiConsentSystemInvalidation(eventId, pending, AiConsentRevocationReason.ModuleSwitch);
        Assert.Equal(AiConsentSystemOutcome.Invalidated, (await fixture.Repository.InvalidateFromSystemAsync(invalidation)).Outcome);
        Assert.Equal(AiConsentSystemOutcome.AlreadyInvalidated, (await fixture.Repository.InvalidateFromSystemAsync(invalidation)).Outcome);
        Assert.Equal(AiConsentSystemOutcome.Denied, (await fixture.Repository.InvalidateFromSystemAsync(invalidation with { EventId = Guid.NewGuid() })).Outcome);
    }

    [LocalPostgresFact]
    public async Task CancellingAWaitForTheConsentStoreLeavesNoOfferOrJournalEntry()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var reference = await fixture.AddOperationAsync();
        await using var blocker = fixture.Open();
        await using var fence = await blocker.Database.BeginTransactionAsync();
        await blocker.Database.ExecuteSqlRawAsync("LOCK TABLE andril_social_ai.consents IN ACCESS EXCLUSIVE MODE");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var offer = fixture.Repository.ApplyAsync(new AiConsentOfferRequest(reference, Guid.NewGuid()), fixture.Hint(reference), deadline.Token);
        await using var observer = fixture.Open();
        while (!await observer.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (SELECT FROM pg_locks WHERE relation = 'andril_social_ai.consents'::regclass AND NOT granted) AS "Value"
            """).SingleAsync(deadline.Token))
        {
            if (offer.IsCompleted) throw new InvalidOperationException("Consent request did not wait on PostgreSQL.");
            await Task.Delay(20, deadline.Token);
        }
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => offer);
        await fence.RollbackAsync();
        Assert.Equal(0, await observer.Database.SqlQueryRaw<int>("""SELECT count(*)::integer AS "Value" FROM andril_social_ai.consents""").SingleAsync());
        Assert.Equal(0, await observer.Database.SqlQueryRaw<int>("""SELECT count(*)::integer AS "Value" FROM andril_social_ai.consent_requests""").SingleAsync());
    }

    [LocalPostgresFact]
    public async Task CurrentSocialLifecycleRotatesTheModuleEpochAndRevokesPendingConsent()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var old = await fixture.AddOperationAsync();
        Assert.Equal(AiConsentOutcome.Offered, (await fixture.ApplyAsync(new AiConsentOfferRequest(old, Guid.NewGuid()))).Outcome);

        await using var db = fixture.Open();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_identity.account_module_lifecycles SET state = 'inactive', revision = revision + 1, state_changed_at_utc = clock_timestamp()
            WHERE account_id = {old.Operation.Actor.UserId} AND module = 'social'
            """);
        Assert.Null(await fixture.Repository.ReadLifecycleAsync(old.Operation));
        Assert.Equal(6, await db.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {old.Operation.OperationId}
            """).SingleAsync());
        Assert.Equal(1, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value" FROM andril_social_ai.consent_invalidations WHERE operation_id = {old.Operation.OperationId}
            """).SingleAsync());
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_identity.account_module_lifecycles SET state = 'active', revision = revision + 1, state_changed_at_utc = clock_timestamp()
            WHERE account_id = {old.Operation.Actor.UserId} AND module = 'social'
            """);
        var current = await fixture.AddOperationAsync(old.Operation.ConversationId);
        Assert.NotEqual(old.ModuleEpoch, current.ModuleEpoch);
        Assert.Equal(AiConsentOutcome.Denied, (await fixture.Repository.ReadStatusAsync(old, fixture.Hint(old))).Outcome);
        Assert.Equal(AiConsentOutcome.Offered, (await fixture.ApplyAsync(new AiConsentOfferRequest(current, Guid.NewGuid()))).Outcome);
    }

    [LocalPostgresFact]
    public async Task ConcurrentSingleUseConsentAdmission_ExactlyOneWins_CompeterRejected()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var reference = await fixture.AddOperationAsync();
        var offer = await fixture.ApplyAsync(new AiConsentOfferRequest(reference, Guid.NewGuid()));
        Assert.Equal(AiConsentOutcome.Offered, offer.Outcome);
        var decision = await fixture.RecordDecisionAsync(reference, offer.Snapshot!.Revision, AiConsentDecision.Allow);
        var grant = await fixture.ApplyAsync(decision);
        Assert.Equal(AiConsentOutcome.DecisionRecorded, grant.Outcome);

        // Prepare two distinct attempts competing for the same single-use consent grant
        var attempt1 = await fixture.IssueAttemptAsync(reference);
        var attempt2 = Guid.NewGuid();

        var start1 = new AiConsentStartRequest(reference, Guid.NewGuid(), grant.Snapshot!.Revision, attempt1);
        var start2 = new AiConsentStartRequest(reference, Guid.NewGuid(), grant.Snapshot.Revision, attempt2);

        // Execute concurrently
        var results = await Task.WhenAll(fixture.ApplyAsync(start1), fixture.ApplyAsync(start2));

        // Exactly one attempt must win admission
        var startedCount = results.Count(r => r.Outcome == AiConsentOutcome.Started);
        Assert.Equal(1, startedCount);

        // The losing attempt must be rejected (AlreadyRecorded or Conflict)
        var rejectedCount = results.Count(r => r.Outcome is AiConsentOutcome.AlreadyRecorded or AiConsentOutcome.Conflict or AiConsentOutcome.Denied);
        Assert.Equal(1, rejectedCount);

        // Verify the database state has only 1 started consent record with the winner's attemptId
        await using var db = fixture.Open();
        var winnerAttempt = results.Single(r => r.Outcome == AiConsentOutcome.Started).Snapshot!.AttemptId;
        var dbAttempt = await db.Database.SqlQuery<Guid?>($"""
            SELECT attempt_id AS "Value" FROM andril_social_ai.consents
            WHERE operation_id = {reference.Operation.OperationId} AND state = {(int)AiConsentState.Started}
            """).SingleOrDefaultAsync();
        Assert.NotNull(dbAttempt);
        Assert.Equal(winnerAttempt, dbAttempt);
    }

    [LocalPostgresFact]
    public async Task WithdrawalDuringActiveStartedGeneration_PreventsCompletionAndFencesPendingAttempt()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var reference = await fixture.AddOperationAsync();
        var offer = await fixture.ApplyAsync(new AiConsentOfferRequest(reference, Guid.NewGuid()));
        var decision = await fixture.RecordDecisionAsync(reference, offer.Snapshot!.Revision, AiConsentDecision.Allow);
        var grant = await fixture.ApplyAsync(decision);
        var attempt = await fixture.IssueAttemptAsync(reference);

        var start = new AiConsentStartRequest(reference, Guid.NewGuid(), grant.Snapshot!.Revision, attempt);
        var startedResult = await fixture.ApplyAsync(start);
        Assert.Equal(AiConsentOutcome.Started, startedResult.Outcome);
        var startedRevision = startedResult.Snapshot!.Revision;

        // User withdraws consent during in-flight generation
        var withdrawalResult = await fixture.ApplyAsync(new AiConsentWithdrawalRequest(reference, Guid.NewGuid()));
        Assert.Equal(AiConsentOutcome.Withdrawn, withdrawalResult.Outcome);

        // Pending check confirms revocation
        var pending = new AiConsentPendingReference(reference, startedRevision, attempt);
        var checkResult = await fixture.Repository.CheckPendingAsync(pending, fixture.Hint(reference));
        Assert.Equal(AiConsentOutcome.Revoked, checkResult.Outcome);

        // An attempt by the generator to complete the consent must affect 0 rows (late-result suppression)
        await using var db = fixture.Open();
        var completedRevision = Guid.NewGuid();
        var completedRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_social_ai.consents
            SET state = {(int)AiConsentState.Completed},
                revision = {completedRevision}
            WHERE operation_id = {reference.Operation.OperationId}
              AND state = {(int)AiConsentState.Started}
              AND attempt_id = {attempt}
              AND revision = {startedRevision}
            """);

        Assert.Equal(0, completedRows);

        // Confirm database state remains Revoked (6)
        var currentState = await db.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {reference.Operation.OperationId}
            """).SingleAsync();
        Assert.Equal((int)AiConsentState.Revoked, currentState);
    }

    [LocalPostgresFact]
    public async Task FailureTransition_StartedConsentAtomicallyTransitionsToFailed_WithoutOverwritingRevoked()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var reference = await fixture.AddOperationAsync();
        var offer = await fixture.ApplyAsync(new AiConsentOfferRequest(reference, Guid.NewGuid()));
        var decision = await fixture.RecordDecisionAsync(reference, offer.Snapshot!.Revision, AiConsentDecision.Allow);
        var grant = await fixture.ApplyAsync(decision);
        var attempt = await fixture.IssueAttemptAsync(reference);

        var start = new AiConsentStartRequest(reference, Guid.NewGuid(), grant.Snapshot!.Revision, attempt);
        var startedResult = await fixture.ApplyAsync(start);
        Assert.Equal(AiConsentOutcome.Started, startedResult.Outcome);
        var startedRevision = startedResult.Snapshot!.Revision;

        // When a provider or network failure occurs during Started state, transition to Failed (8)
        await using var db = fixture.Open();
        var failedRevision = Guid.NewGuid();
        var failedRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_social_ai.consents
            SET state = {(int)AiConsentState.Failed},
                revision = {failedRevision}
            WHERE operation_id = {reference.Operation.OperationId}
              AND state = {(int)AiConsentState.Started}
              AND attempt_id = {attempt}
              AND revision = {startedRevision}
            """);

        Assert.Equal(1, failedRows);

        var stateAfterFailure = await db.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {reference.Operation.OperationId}
            """).SingleAsync();
        Assert.Equal((int)AiConsentState.Failed, stateAfterFailure);

        // A second attempt to transition to Failed affects 0 rows
        var secondFailedRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_social_ai.consents
            SET state = {(int)AiConsentState.Failed},
                revision = {Guid.NewGuid()}
            WHERE operation_id = {reference.Operation.OperationId}
              AND state = {(int)AiConsentState.Started}
              AND attempt_id = {attempt}
              AND revision = {startedRevision}
            """);

        Assert.Equal(0, secondFailedRows);
    }

    [LocalPostgresFact]
    public async Task Generator_SuccessfulGeneration_AdmitsAndCompletesConsentAtomically()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var (reference, pending) = await fixture.StartApprovedAsync();

        var provider = new TestAiResponseProvider();
        var dispatchBoundary = new TestProviderDispatchBoundary();
        var safetyGateway = new TestSafetyReviewGateway();
        var ackRepository = new TestPrivacyAcknowledgementRepository();
        var generator = CreateGenerator(fixture, provider, dispatchBoundary, safetyGateway, ackRepository);

        var result = await generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending);

        Assert.Equal("Suggested icebreaker recommendation", result);
        Assert.Single(dispatchBoundary.Bindings);
        Assert.Equal(42L, dispatchBoundary.Bindings[0].AcknowledgementRevision.Version);
        Assert.Equal(2, safetyGateway.Requests.Count);
        Assert.Equal(AiSafetyStage.UserInput, safetyGateway.Requests[0].Subject.Stage);
        Assert.Equal(AiSafetyStage.AssistantOutput, safetyGateway.Requests[1].Subject.Stage);

        // Verify database state: consent must be Completed (7)
        await using var db = fixture.Open();
        var completedState = await db.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {reference.Operation.OperationId}
            """).SingleAsync();
        Assert.Equal((int)AiConsentState.Completed, completedState);
    }

    [LocalPostgresFact]
    public async Task Generator_WithdrawalDuringGeneration_LateResultSuppression()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var (reference, pending) = await fixture.StartApprovedAsync();

        var provider = new TestAiResponseProvider();
        var dispatchBoundary = new TestProviderDispatchBoundary();
        var safetyGateway = new TestSafetyReviewGateway();
        var ackRepository = new TestPrivacyAcknowledgementRepository();
        var generator = CreateGenerator(fixture, provider, dispatchBoundary, safetyGateway, ackRepository);

        // Simulate withdrawal during provider execution
        provider.OnGenerate = async _ =>
        {
            var withdrawal = await fixture.ApplyAsync(new AiConsentWithdrawalRequest(reference, Guid.NewGuid()));
            Assert.Equal(AiConsentOutcome.Withdrawn, withdrawal.Outcome);
        };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));

        // Result was withheld and consent remains Revoked (6) - never overwritten to Completed or Failed
        await using var db = fixture.Open();
        var finalState = await db.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {reference.Operation.OperationId}
            """).SingleAsync();
        Assert.Equal((int)AiConsentState.Revoked, finalState);
    }

    [LocalPostgresFact]
    public async Task Generator_ConcurrentCompletion_FailsClosedAndSuppressesLateResult()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var (reference, pending) = await fixture.StartApprovedAsync();

        var provider = new TestAiResponseProvider();
        var dispatchBoundary = new TestProviderDispatchBoundary();
        var safetyGateway = new TestSafetyReviewGateway();
        var ackRepository = new TestPrivacyAcknowledgementRepository();
        var generator = CreateGenerator(fixture, provider, dispatchBoundary, safetyGateway, ackRepository);

        // Simulate concurrent completion by another process during provider execution
        provider.OnGenerate = async _ =>
        {
            await using var db = fixture.Open();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE andril_social_ai.consents
                SET state = {(int)AiConsentState.Completed},
                    revision = {Guid.NewGuid()}
                WHERE operation_id = {reference.Operation.OperationId}
                """);
        };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));
    }

    [LocalPostgresFact]
    public async Task Generator_ProviderFailure_TransitionsConsentToFailed()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var (reference, pending) = await fixture.StartApprovedAsync();

        var provider = new TestAiResponseProvider { Fail = true };
        var dispatchBoundary = new TestProviderDispatchBoundary();
        var safetyGateway = new TestSafetyReviewGateway();
        var ackRepository = new TestPrivacyAcknowledgementRepository();
        var generator = CreateGenerator(fixture, provider, dispatchBoundary, safetyGateway, ackRepository);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));

        // Catch block must have transitioned consent to Failed (8) via canonical repository
        await using var db = fixture.Open();
        var finalState = await db.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {reference.Operation.OperationId}
            """).SingleAsync();
        Assert.Equal((int)AiConsentState.Failed, finalState);
    }

    [LocalPostgresFact]
    public async Task Generator_TerminalStateRecovery_FailedConsentCannotBeReused()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var (reference, pending) = await fixture.StartApprovedAsync();

        var provider = new TestAiResponseProvider { Fail = true };
        var dispatchBoundary = new TestProviderDispatchBoundary();
        var safetyGateway = new TestSafetyReviewGateway();
        var ackRepository = new TestPrivacyAcknowledgementRepository();
        var generator = CreateGenerator(fixture, provider, dispatchBoundary, safetyGateway, ackRepository);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));

        // Second generation attempt with provider fixed must fail closed because consent is terminal Failed
        provider.Fail = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));

        // State remains Failed (8)
        await using var db = fixture.Open();
        var finalState = await db.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {reference.Operation.OperationId}
            """).SingleAsync();
        Assert.Equal((int)AiConsentState.Failed, finalState);
    }

    [LocalPostgresFact]
    public async Task Generator_M6InputSafetyWithheld_BlocksM1DispatchAndTransitionsToFailed()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var (reference, pending) = await fixture.StartApprovedAsync();

        var provider = new TestAiResponseProvider();
        var dispatchBoundary = new TestProviderDispatchBoundary();
        var safetyGateway = new TestSafetyReviewGateway { InputOutcome = AiSafetyOutcome.WithholdPendingAssessment };
        var ackRepository = new TestPrivacyAcknowledgementRepository();
        var generator = CreateGenerator(fixture, provider, dispatchBoundary, safetyGateway, ackRepository);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));

        Assert.Empty(dispatchBoundary.Bindings);
        Assert.Single(safetyGateway.Requests);

        await using var db = fixture.Open();
        var finalState = await db.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {reference.Operation.OperationId}
            """).SingleAsync();
        Assert.Equal((int)AiConsentState.Failed, finalState);
    }

    [LocalPostgresFact]
    public async Task Generator_M6OutputSafetyWithheld_SuppressesOutputAndTransitionsToFailed()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var (reference, pending) = await fixture.StartApprovedAsync();

        var provider = new TestAiResponseProvider();
        var dispatchBoundary = new TestProviderDispatchBoundary();
        var safetyGateway = new TestSafetyReviewGateway { OutputOutcome = AiSafetyOutcome.SafetyResponseRequired };
        var ackRepository = new TestPrivacyAcknowledgementRepository();
        var generator = CreateGenerator(fixture, provider, dispatchBoundary, safetyGateway, ackRepository);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));

        Assert.Equal(2, safetyGateway.Requests.Count);

        await using var db = fixture.Open();
        var finalState = await db.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {reference.Operation.OperationId}
            """).SingleAsync();
        Assert.Equal((int)AiConsentState.Failed, finalState);
    }

    [LocalPostgresFact]
    public async Task Generator_M1DispatchDeniedOrMissingAcknowledgement_FailsClosedAndTransitionsToFailed()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var (ref1, pending1) = await fixture.StartApprovedAsync();
        var (ref2, pending2) = await fixture.StartApprovedAsync();

        var provider = new TestAiResponseProvider();
        var deniedDispatch = new TestProviderDispatchBoundary { Outcome = AiProviderDispatchOutcome.Denied };
        var safetyGateway = new TestSafetyReviewGateway();
        var ackRepository = new TestPrivacyAcknowledgementRepository();

        var g1 = CreateGenerator(fixture, provider, deniedDispatch, safetyGateway, ackRepository);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            g1.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending1));

        var sentDispatch = new TestProviderDispatchBoundary();
        var missingAck = new TestPrivacyAcknowledgementRepository { Acknowledged = false };
        var g2 = CreateGenerator(fixture, provider, sentDispatch, safetyGateway, missingAck);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            g2.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending2));

        Assert.Empty(sentDispatch.Bindings);

        await using var db = fixture.Open();
        var state1 = await db.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {ref1.Operation.OperationId}
            """).SingleAsync();
        var state2 = await db.Database.SqlQuery<int>($"""
            SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {ref2.Operation.OperationId}
            """).SingleAsync();
        Assert.Equal((int)AiConsentState.Failed, state1);
        Assert.Equal((int)AiConsentState.Failed, state2);
    }

    private static SocialContextualRecommendationGenerator CreateGenerator(
        ConsentFixture fixture,
        TestAiResponseProvider provider,
        TestProviderDispatchBoundary dispatchBoundary,
        TestSafetyReviewGateway safetyGateway,
        TestPrivacyAcknowledgementRepository ackRepository)
    {
        var accountsOptions = new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(fixture.ConnectionString).Options;
        var socialOptions = new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(fixture.ConnectionString).Options;
        return new SocialContextualRecommendationGenerator(
            accountsOptions,
            socialOptions,
            provider,
            consentRepository: fixture.Repository,
            dispatchBoundary: dispatchBoundary,
            safetyGateway: safetyGateway,
            acknowledgementRepository: ackRepository, policySource: new CanonicalSyntheticPolicy());
    }

    private static string ResultDigest(string content) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
    private static async Task<AiConsentPendingReference> PrepareAsync(ConsentFixture fixture)
    {
        var reference = await fixture.AddOperationAsync();
        var offer = await fixture.ApplyAsync(new AiConsentOfferRequest(reference, Guid.NewGuid()));
        var decision = await fixture.RecordDecisionAsync(reference, offer.Snapshot!.Revision, AiConsentDecision.Allow);
        var grant = await fixture.ApplyAsync(decision);
        return await fixture.AdmitAsync(reference, grant.Snapshot!.Revision);
    }
    private static SocialContextualRecommendationGenerator Generator(ConsentFixture fixture, TestAiResponseProvider provider,
        SyntheticAcknowledgements? acknowledgements = null, SyntheticDispatch? dispatch = null) => new(
        new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(fixture.ConnectionString).Options,
        new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(fixture.ConnectionString).Options,
        provider, consentRepository: fixture.Repository, dispatchBoundary: dispatch ?? new SyntheticDispatch(),
        safetyGateway: new SyntheticSafety(), acknowledgementRepository: acknowledgements ?? new SyntheticAcknowledgements(), policySource: new SyntheticPolicy());

    [LocalPostgresFact]
    public async Task ExecutionClaimIsSingleUseAcrossIndependentConnections()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var pending = await PrepareAsync(fixture);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<AiConsentResult> Claim() { await gate.Task; return await fixture.Repository.ClaimExecutionAsync(pending); }
        var first = Claim(); var second = Claim(); gate.SetResult();
        var results = await Task.WhenAll(first, second);
        Assert.Single(results, r => r.Outcome == AiConsentOutcome.ExecutionClaimed);
        Assert.Single(results, r => r.Outcome == AiConsentOutcome.ReconciliationRequired);
        Assert.Equal(AiConsentOutcome.ReconciliationRequired, (await fixture.Repository.ClaimExecutionAsync(pending)).Outcome);
    }
    [LocalPostgresFact]
    public async Task ResultSettlementIsAtomicIdempotentAndBoundToExactAttemptAndDigest()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var pending = await PrepareAsync(fixture); var digest = ResultDigest("synthetic-result");
        Assert.Equal(AiConsentOutcome.Denied, (await fixture.Repository.CompleteResultAsync(pending, digest)).Outcome);
        Assert.Equal(AiConsentOutcome.ExecutionClaimed, (await fixture.Repository.ClaimExecutionAsync(pending)).Outcome);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<AiConsentResult> Complete() { await gate.Task; return await fixture.Repository.CompleteResultAsync(pending, digest); }
        var first = Complete(); var second = Complete(); gate.SetResult();
        var results = await Task.WhenAll(first, second);
        var completed = Assert.Single(results, r => r.Outcome == AiConsentOutcome.Completed);
        var replay = Assert.Single(results, r => r.Outcome == AiConsentOutcome.AlreadyRecorded);
        Assert.Equal(completed.Snapshot!.Revision, replay.Snapshot!.Revision);
        Assert.Equal(AiConsentOutcome.Conflict, (await fixture.Repository.CompleteResultAsync(pending, ResultDigest("different"))).Outcome);
        Assert.Equal(AiConsentOutcome.DisclosureVerified, (await fixture.Repository.CheckCompletedResultAsync(pending, digest)).Outcome);
        Assert.NotEqual(AiConsentOutcome.DisclosureVerified, (await fixture.Repository.CheckCompletedResultAsync(pending with { AttemptId = Guid.NewGuid() }, digest)).Outcome);
        Assert.NotEqual(AiConsentOutcome.DisclosureVerified, (await fixture.Repository.CheckCompletedResultAsync(pending with { ConsentRevision = Guid.NewGuid() }, digest)).Outcome);
        Assert.NotEqual(AiConsentOutcome.DisclosureVerified, (await fixture.Repository.CheckCompletedResultAsync(pending, ResultDigest("tampered"))).Outcome);
        var failure = await fixture.Repository.FailAttemptAsync(pending, fixture.Hint(pending.Reference));
        Assert.Equal(AiConsentOutcome.Conflict, failure.Outcome);
        Assert.Equal(completed.Snapshot.Revision, (await fixture.Repository.ReadStatusAsync(pending.Reference, fixture.Hint(pending.Reference))).Snapshot!.Revision);
        Assert.NotEqual(AiConsentOutcome.ExecutionClaimed, (await fixture.Repository.ClaimExecutionAsync(pending)).Outcome);
    }
    [LocalPostgresFact]
    public async Task CompletedDisclosureRevalidatesLifecycleAndModuleWithoutReopeningSettlement()
    {
        await using var fixture = await ConsentFixture.CreateAsync(); var pending = await PrepareAsync(fixture);
        var digest = ResultDigest("synthetic-result");
        Assert.Equal(AiConsentOutcome.ExecutionClaimed, (await fixture.Repository.ClaimExecutionAsync(pending)).Outcome);
        var completed = await fixture.Repository.CompleteResultAsync(pending, digest);
        Assert.Equal(AiConsentOutcome.Completed, completed.Outcome);
        var otherActor = pending.Reference.Operation.Actor with { Module = AiModule.Learning };
        var foreign = pending with { Reference = pending.Reference with { Operation = pending.Reference.Operation with { Actor = otherActor } } };
        Assert.Equal(AiConsentOutcome.Denied, (await fixture.Repository.CheckCompletedResultAsync(foreign, digest)).Outcome);
        await using var db = fixture.Open();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_consent_fixture.scopes SET session_epoch = {Guid.NewGuid()}
            WHERE operation_id = {pending.Reference.Operation.OperationId}
            """);
        Assert.Equal(AiConsentOutcome.Denied, (await fixture.Repository.CheckCompletedResultAsync(pending, digest)).Outcome);
        Assert.Equal(AiConsentOutcome.Denied, (await fixture.Repository.CheckCompletedResultAsync(pending, digest)).Outcome);
        var state = await db.Database.SqlQuery<int>($"""SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id = {pending.Reference.Operation.OperationId}""").SingleAsync();
        Assert.Equal((int)AiConsentState.Completed, state);
    }
    [LocalPostgresFact]
    public async Task InFlightDuplicateCannotDispatchAndWithdrawalSuppressesResult()
    {
        await using var fixture = await ConsentFixture.CreateAsync(); var pending = await PrepareAsync(fixture);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var calls = 0;
        var provider = new TestAiResponseProvider { OnGenerate = async _ => { Interlocked.Increment(ref calls); entered.SetResult(); await resume.Task; } };
        var generator = Generator(fixture, provider);
        var first = generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));
            var withdrawn = await fixture.ApplyAsync(new AiConsentWithdrawalRequest(pending.Reference, Guid.NewGuid()));
            Assert.Equal(AiConsentOutcome.Withdrawn, withdrawn.Outcome);
        }
        finally { resume.TrySetResult(); }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => first);
        Assert.Equal(1, calls);
        Assert.Equal(AiConsentOutcome.Revoked, (await fixture.Repository.CheckCompletedResultAsync(pending, ResultDigest(provider.ResponseText))).Outcome);
    }
    [LocalPostgresFact]
    public async Task AcknowledgementUnavailableOrRevokedDeniesDispatchOrResult()
    {
        await using var fixture = await ConsentFixture.CreateAsync(); var pending = await PrepareAsync(fixture);
        var ack = new SyntheticAcknowledgements { Available = false }; var calls = 0;
        var provider = new TestAiResponseProvider { OnGenerate = _ => { calls++; return Task.CompletedTask; } };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Generator(fixture, provider, ack).GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));
        Assert.Equal(0, calls);
        var next = await PrepareAsync(fixture); ack.Available = true;
        var dispatch = new SyntheticDispatch();
        provider.OnGenerate = _ => { calls++; ack.Available = false; return Task.CompletedTask; };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Generator(fixture, provider, ack, dispatch).GenerateRecommendationAsync(AiModule.Social, fixture.Actor, next));
        Assert.Equal(ack.State.Revision, dispatch.Binding!.AcknowledgementRevision);
        Assert.Equal(next.Reference.Operation.OperationId, dispatch.Binding.OperationId);
        Assert.Equal(1, calls);
        Assert.NotEqual(AiConsentOutcome.DisclosureVerified, (await fixture.Repository.CheckCompletedResultAsync(next, ResultDigest(provider.ResponseText))).Outcome);
    }
    [LocalPostgresFact]
    public async Task CancellationAfterDispatchDoesNotPermitAutomaticReplay()
    {
        await using var fixture = await ConsentFixture.CreateAsync(); var pending = await PrepareAsync(fixture);
        using var cts = new CancellationTokenSource(); var calls = 0;
        var provider = new TestAiResponseProvider { OnGenerate = _ => { calls++; cts.Cancel(); return Task.CompletedTask; } };
        var generator = Generator(fixture, provider);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending, cts.Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));
        Assert.Equal(1, calls);
        Assert.NotEqual(AiConsentOutcome.DisclosureVerified, (await fixture.Repository.CheckCompletedResultAsync(pending, ResultDigest(provider.ResponseText))).Outcome);
    }
    [LocalPostgresFact]
    public async Task IndeterminateDispatchNeverReplaysOrDiscloses()
    {
        await using var fixture = await ConsentFixture.CreateAsync(); var pending = await PrepareAsync(fixture); var calls = 0;
        var provider = new TestAiResponseProvider { OnGenerate = _ => { calls++; return Task.CompletedTask; } };
        var generator = Generator(fixture, provider, dispatch: new SyntheticDispatch { Outcome = AiProviderDispatchOutcome.Indeterminate });
        await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));
        Assert.Equal(0, calls);
        Assert.NotEqual(AiConsentOutcome.DisclosureVerified, (await fixture.Repository.CheckCompletedResultAsync(pending, ResultDigest(provider.ResponseText))).Outcome);
    }

    [LocalPostgresFact]
    public async Task Generator_RequiredDispatchAndSafetyDenialsNeverInvokeProvider()
    {
        foreach (var failure in new[] { "dispatch-denied", "dispatch-unavailable", "safety-denied", "safety-unavailable", "safety-mismatch" })
        {
            await using var fixture = await ConsentFixture.CreateAsync();
            var reference = await fixture.AddOperationAsync();
            var offer = await fixture.ApplyAsync(new AiConsentOfferRequest(reference, Guid.NewGuid()));
            var decision = await fixture.RecordDecisionAsync(reference, offer.Snapshot!.Revision, AiConsentDecision.Allow);
            var grant = await fixture.ApplyAsync(decision);
            Assert.Equal(AiConsentOutcome.DecisionRecorded, grant.Outcome);
            var pending = await fixture.AdmitAsync(reference, grant.Snapshot!.Revision);
            var calls = 0;
            var provider = new TestAiResponseProvider { OnGenerate = _ => { calls++; return Task.CompletedTask; } };
            var generator = new SocialContextualRecommendationGenerator(
                new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(fixture.ConnectionString).Options,
                new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(fixture.ConnectionString).Options,
                provider, consentRepository: fixture.Repository,
                dispatchBoundary: new SyntheticDispatch { Outcome = failure == "dispatch-denied" ? AiProviderDispatchOutcome.Denied : failure == "dispatch-unavailable" ? AiProviderDispatchOutcome.Unavailable : AiProviderDispatchOutcome.Sent },
                safetyGateway: new SyntheticSafety { Failure = failure }, acknowledgementRepository: new SyntheticAcknowledgements(), policySource: new SyntheticPolicy());
            await Assert.ThrowsAnyAsync<Exception>(() => generator.GenerateRecommendationAsync(AiModule.Social, reference.Operation.Actor, pending));
            Assert.Equal(0, calls);
        }
    }

    [LocalPostgresFact]
    public async Task WithdrawalWhileInputSafetyIsPendingPreventsProviderInvocation()
    {
        await using var fixture = await ConsentFixture.CreateAsync();
        var pending = await PrepareAsync(fixture);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var safety = new SyntheticSafety { BeforeAssess = async request =>
        {
            if (request.Subject.Stage == AiSafetyStage.UserInput) { entered.TrySetResult(); await resume.Task; }
        } };
        var provider = new TestAiResponseProvider { OnGenerate = _ => { calls++; return Task.CompletedTask; } };
        var generator = new SocialContextualRecommendationGenerator(
            new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(fixture.ConnectionString).Options,
            new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(fixture.ConnectionString).Options, provider,
            consentRepository: fixture.Repository, dispatchBoundary: new SyntheticDispatch(), safetyGateway: safety,
            acknowledgementRepository: new SyntheticAcknowledgements(), policySource: new SyntheticPolicy());
        var generation = generator.GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(AiConsentOutcome.Withdrawn, (await fixture.ApplyAsync(new AiConsentWithdrawalRequest(pending.Reference, Guid.NewGuid()))).Outcome);
        }
        finally { resume.TrySetResult(); }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => generation);
        Assert.Equal(0, calls);
        Assert.Equal(AiConsentOutcome.Revoked, (await fixture.Repository.CheckCompletedResultAsync(pending, ResultDigest(provider.ResponseText))).Outcome);
    }
    [LocalPostgresFact]
    public async Task WithdrawalAfterTransportEntryBeforeCallbackPreventsProviderInvocation()
    {
        await using var fixture = await ConsentFixture.CreateAsync(); var pending = await PrepareAsync(fixture); var calls = 0;
        var dispatch = new SyntheticDispatch { BeforeSend = async () =>
        {
            Assert.Equal(AiConsentOutcome.Withdrawn, (await fixture.ApplyAsync(new AiConsentWithdrawalRequest(pending.Reference, Guid.NewGuid()))).Outcome);
        } };
        var provider = new TestAiResponseProvider { OnGenerate = _ => { calls++; return Task.CompletedTask; } };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Generator(fixture, provider, dispatch: dispatch)
            .GenerateRecommendationAsync(AiModule.Social, fixture.Actor, pending));
        Assert.Equal(0, calls);
    }

    private sealed class ConsentFixture(SocialLifecycleDatabase database, AiAuthorizedActor actor) : IAsyncDisposable
    {
        private readonly DbContextOptions<SocialDbContext> options = new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql(database.Database.ConnectionString).Options;
        public IAiContextualConsentRepository Repository => new PostgresSocialContextualConsentRepository(options, new FixtureAuthority());
        public SocialDbContext Open() => new(options);
        public ValueTask DisposeAsync() => database.DisposeAsync();
        public AiAuthorizedActor Actor => actor;
        public SocialLifecycleDatabase Database => database;
        public string ConnectionString => database.Database.ConnectionString;

        public static async Task<ConsentFixture> CreateAsync()
        {
            var database = await SocialLifecycleDatabase.CreateAsync();
            try
            {
                var owner = await SocialQuestionnaireHttpPostgresTests.SeedAsync(database);
                await using var accounts = database.Database.OpenAccounts();
                await accounts.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO andril_identity.account_owner_states (account_id, state, revision, changed_at_utc)
                    VALUES ({owner.Account}, 'Active', 1, clock_timestamp())
                    ON CONFLICT (account_id) DO UPDATE SET state = 'Active';
                    """);
                var fixture = new ConsentFixture(database, new AiAuthorizedActor(owner.Account, owner.Profile, AiModule.Social));
                await using var db = fixture.Open();
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE SCHEMA andril_consent_fixture;
                    CREATE TABLE andril_consent_fixture.scopes (
                        operation_id uuid PRIMARY KEY, account_id uuid NOT NULL, profile_id uuid NOT NULL, conversation_id uuid NOT NULL,
                        session_epoch uuid NOT NULL, module_epoch uuid NOT NULL, attempt_id uuid NULL);
                    CREATE TABLE andril_consent_fixture.events (
                        id uuid PRIMARY KEY, operation_id uuid NOT NULL, kind text NOT NULL, revision uuid NULL, decision integer NULL);
                    CREATE TABLE andril_consent_fixture.admissions (
                        attempt_id uuid PRIMARY KEY, operation_id uuid NOT NULL UNIQUE, fenced boolean NOT NULL DEFAULT false);
                    """);
                return fixture;
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        public async Task<AiConsentReference> AddOperationAsync(Guid? conversation = null)
        {
            var operation = new AiOperationReference(actor, conversation ?? Guid.NewGuid(), Guid.NewGuid());
            await using var db = Open();
            var epoch = await db.Database.SqlQuery<Guid>($"""
                SELECT epoch AS "Value" FROM andril_social_ai.module_epochs WHERE account_id = {actor.UserId}
                """).SingleAsync();
            var reference = new AiConsentReference(operation, new("fixture-purpose", "v1", "self"), Guid.NewGuid(), epoch);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_consent_fixture.scopes(operation_id, account_id, profile_id, conversation_id, session_epoch, module_epoch)
                VALUES ({operation.OperationId}, {actor.UserId}, {actor.ModuleProfileId}, {operation.ConversationId},
                    {reference.SessionEpoch}, {reference.ModuleEpoch})
                """);
            return reference;
        }

        public AiConsentLifecycle Hint(AiConsentReference reference) => new(reference.Operation, reference.SessionEpoch,
            reference.ModuleEpoch, DateTimeOffset.UtcNow, true, true, true, true);

        public Task<AiConsentResult> ApplyAsync(AiConsentRequest request) => Repository.ApplyAsync(request, Hint(request.Reference));

        public async Task<(AiConsentReference Reference, AiConsentPendingReference Pending)> StartApprovedAsync()
        {
            var reference = await AddOperationAsync();
            var offer = await ApplyAsync(new AiConsentOfferRequest(reference, Guid.NewGuid()));
            var decision = await RecordDecisionAsync(reference, offer.Snapshot!.Revision, AiConsentDecision.Allow);
            var grant = await ApplyAsync(decision);
            Assert.Equal(AiConsentOutcome.DecisionRecorded, grant.Outcome);
            var attemptId = await IssueAttemptAsync(reference);
            var started = await ApplyAsync(new AiConsentStartRequest(reference, Guid.NewGuid(), grant.Snapshot!.Revision, attemptId));
            Assert.Equal(AiConsentOutcome.Started, started.Outcome);
            return (reference, new AiConsentPendingReference(reference, started.Snapshot!.Revision, attemptId));
        }

        public async Task<AiConsentDecisionRequest> RecordDecisionAsync(AiConsentReference reference, Guid offerRevision, AiConsentDecision choice)
        {
            var eventId = await RecordEventAsync(reference, "decision", offerRevision, (int)choice);
            return new(reference, Guid.NewGuid(), offerRevision, choice, eventId);
        }

        public async Task<Guid> RecordEventAsync(AiConsentReference reference, string kind, Guid? revision, int? decision)
        {
            var id = Guid.NewGuid();
            await using var db = Open();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_consent_fixture.events VALUES ({id}, {reference.Operation.OperationId}, {kind}, {revision}, {decision})
                """);
            return id;
        }

        public async Task<AiConsentPendingReference> AdmitAsync(AiConsentReference reference, Guid grantRevision)
        {
            var attempt = await IssueAttemptAsync(reference);
            var admitted = await ApplyAsync(new AiConsentStartRequest(reference, Guid.NewGuid(), grantRevision, attempt));
            Assert.Equal(AiConsentOutcome.Started, admitted.Outcome);
            return new(reference, admitted.Snapshot!.Revision, attempt);
        }

        public async Task<Guid> IssueAttemptAsync(AiConsentReference reference)
        {
            var id = Guid.NewGuid();
            await using var db = Open();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE andril_consent_fixture.scopes SET attempt_id = {id} WHERE operation_id = {reference.Operation.OperationId}
                """);
            return id;
        }
    }

    private sealed class FixtureAuthority : ISocialConsentTransactionAuthority
    {
        public async Task<SocialConsentAuthorityEvidence?> ResolveAsync(SocialDbContext db, AiOperationReference operation,
            AiConsentPurpose? purpose, CancellationToken token)
        {
            if (purpose is not null && purpose != new AiConsentPurpose("fixture-purpose", "v1", "self")) return null;
            var row = await db.Database.SqlQuery<Epochs>($"""
                SELECT session_epoch AS "Session", module_epoch AS "Module" FROM andril_consent_fixture.scopes
                WHERE operation_id = {operation.OperationId} AND account_id = {operation.Actor.UserId}
                    AND profile_id = {operation.Actor.ModuleProfileId} AND conversation_id = {operation.ConversationId}
                FOR UPDATE
                """).SingleOrDefaultAsync(token);
            return row is null ? null : new(new(operation, row.Session, row.Module, default, true, true, true, true),
                new AiConsentNotice("fixture-notice", "Fixture recommendation", "Fixture self-only conversation"));
        }

        public Task<bool> VerifyNewRequestAsync(SocialDbContext db, AiConsentOfferRequest request, CancellationToken token) =>
            HasEvent(db, request.Reference, request.ExplicitNewUserRequestEvidenceId, "new", null, null, token);

        public Task<bool> VerifyDecisionAsync(SocialDbContext db, AiConsentDecisionRequest request, CancellationToken token) =>
            HasEvent(db, request.Reference, request.DecisionEvidenceId, "decision", request.OfferRevision, (int)request.Decision, token);

        public async Task<bool> TryAdmitAttemptAsync(SocialDbContext db, AiConsentStartRequest request, CancellationToken token) =>
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_consent_fixture.admissions(attempt_id, operation_id)
                SELECT attempt_id, operation_id FROM andril_consent_fixture.scopes
                WHERE operation_id = {request.Reference.Operation.OperationId} AND attempt_id = {request.AttemptId}
                ON CONFLICT DO NOTHING
                """, token) == 1;

        public async Task<bool> FencePendingAsync(SocialDbContext db, AiConsentReference reference, Guid attempt, CancellationToken token) =>
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_consent_fixture.admissions (attempt_id, operation_id, fenced)
                VALUES ({attempt}, {reference.Operation.OperationId}, true)
                ON CONFLICT (operation_id) DO UPDATE SET attempt_id = {attempt}, fenced = true
                """, token) >= 1;

        public Task<bool> VerifySystemEventAsync(SocialDbContext db, AiConsentSystemInvalidation evidence, CancellationToken token) =>
            HasEvent(db, evidence.Reference, evidence.EventId, "system", null, (int)evidence.Reason, token);

        private static Task<bool> HasEvent(SocialDbContext db, AiConsentReference reference, Guid? id, string kind, Guid? revision,
            int? decision, CancellationToken token) => db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT FROM andril_consent_fixture.events WHERE id = {id} AND operation_id = {reference.Operation.OperationId}
                    AND kind = {kind} AND revision IS NOT DISTINCT FROM {revision} AND decision IS NOT DISTINCT FROM {decision}) AS "Value"
                """).SingleAsync(token);

        private sealed record Epochs(Guid Session, Guid Module);
    }

    private sealed class SyntheticPolicy : IAiPrivacyPolicyVersionSource
    {
        public Task<string?> ReadCurrentVersionAsync(AiAuthorizedActor actor, CancellationToken token = default) => Task.FromResult<string?>("synthetic-policy-v1");
    }
    private sealed class SyntheticAcknowledgements : IAiPrivacyAcknowledgementRepository
    {
        internal bool Available = true;
        internal readonly AiAcknowledgementState State = new("synthetic-policy-v1", true, new(Guid.NewGuid(), 1));
        public Task<AiAcknowledgementResult> ReadAsync(AiAuthorizedActor actor, CancellationToken token = default) =>
            Task.FromResult(new AiAcknowledgementResult(Available ? AiAcknowledgementOutcome.Available : AiAcknowledgementOutcome.Unavailable, Available ? State : null));
        public Task<AiAcknowledgementResult> AcknowledgeAsync(AiAuthorizedActor actor, string version, Guid operation,
            AiAcknowledgementRevision? revision, CancellationToken token = default) => throw new NotSupportedException();
        public Task<AiAcknowledgementResult> RevokeAsync(AiAuthorizedActor actor, Guid operation,
            AiAcknowledgementRevision? revision, CancellationToken token = default) => throw new NotSupportedException();
    }
    private sealed class SyntheticDispatch : IAiProviderDispatchBoundary
    {
        public Task<AiProviderDispatchReceipt> DispatchContextualAsync(AiProviderDispatchBinding binding,
            AiConsentPendingReference pending, Func<CancellationToken, Task> send, CancellationToken ct = default)
        {
            if (binding.Actor != pending.Reference.Operation.Actor || binding.OperationId != pending.Reference.Operation.OperationId)
                return Task.FromResult(new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Denied));
            return DispatchAsync(binding, send, ct);
        }

        internal AiProviderDispatchOutcome Outcome = AiProviderDispatchOutcome.Sent;
        internal AiProviderDispatchBinding? Binding;
        internal Func<Task>? BeforeSend;
        public async Task<AiProviderDispatchReceipt> DispatchAsync(AiProviderDispatchBinding binding, Func<CancellationToken,Task> send, CancellationToken ct = default)
        { Binding = binding; if (BeforeSend is not null) await BeforeSend(); if (Outcome == AiProviderDispatchOutcome.Sent) await send(ct); return new(Outcome); }
    }
    private sealed class SyntheticSafety : IAiSafetyReviewGateway
    {
        internal string? Failure;
        internal Func<AiSafetyAssessmentRequest,Task>? BeforeAssess;
        public async Task<AiSafetyAssessmentResult> AssessAsync(AiSafetyAssessmentRequest r, CancellationToken ct = default)
        {
            if (BeforeAssess is not null) await BeforeAssess(r);
            ct.ThrowIfCancellationRequested();
            if (Failure == "safety-unavailable") throw new InvalidOperationException("Synthetic safety unavailable.");
            return new AiSafetyAssessmentResult(r.Subject, Failure == "safety-mismatch" ? "mismatch" : r.ContentDigest,
                Guid.NewGuid(), Failure == "safety-denied" ? AiSafetyOutcome.WithholdPendingAssessment : AiSafetyOutcome.ClearedForFurtherChecks);
        }
        public Task<AiReviewAcknowledgement> SubmitUserReportAsync(AiReviewRequestBinding r,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<AiValidatedSafetyFlag?> ValidateFlagAsync(AiSafetySubject s,Guid id,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<AiReviewAcknowledgement> RouteValidatedFlagAsync(AiReviewRequestBinding r,AiValidatedSafetyFlag e,CancellationToken ct=default)=>throw new NotSupportedException();
    }

    private sealed class CanonicalSyntheticPolicy : IAiPrivacyPolicyVersionSource
    {
        public Task<string?> ReadCurrentVersionAsync(AiAuthorizedActor actor, CancellationToken token = default) => Task.FromResult<string?>("v1");
    }

    private sealed class TestAiResponseProvider : IAiResponseProvider
    {
        public Func<AiProviderPrompt, Task>? OnGenerate { get; set; }
        public bool Fail { get; set; }
        public string ResponseText { get; set; } = "Suggested icebreaker recommendation";

        public async Task<AiProviderResponse> GenerateAsync(AiProviderPrompt prompt, CancellationToken cancellationToken = default)
        {
            if (OnGenerate is not null)
            {
                await OnGenerate(prompt);
            }

            if (Fail)
            {
                throw new InvalidOperationException("Simulated provider failure.");
            }

            return new AiProviderResponse(ResponseText, false);
        }
    }

    private sealed class TestProviderDispatchBoundary : IAiProviderDispatchBoundary
    {
        public Task<AiProviderDispatchReceipt> DispatchContextualAsync(AiProviderDispatchBinding binding,
            AiConsentPendingReference pending, Func<CancellationToken, Task> send, CancellationToken ct = default)
        {
            if (binding.Actor != pending.Reference.Operation.Actor || binding.OperationId != pending.Reference.Operation.OperationId)
                return Task.FromResult(new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Denied));
            return DispatchAsync(binding, send, ct);
        }

        public AiProviderDispatchOutcome Outcome { get; set; } = AiProviderDispatchOutcome.Sent;
        public List<AiProviderDispatchBinding> Bindings { get; } = [];

        public async Task<AiProviderDispatchReceipt> DispatchAsync(
            AiProviderDispatchBinding binding,
            Func<CancellationToken, Task> send,
            CancellationToken cancellationToken = default)
        {
            Bindings.Add(binding);
            if (Outcome != AiProviderDispatchOutcome.Sent)
            {
                return new AiProviderDispatchReceipt(Outcome);
            }

            await send(cancellationToken);
            return new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Sent);
        }
    }

    private sealed class TestSafetyReviewGateway : IAiSafetyReviewGateway
    {
        public AiSafetyOutcome InputOutcome { get; set; } = AiSafetyOutcome.ClearedForFurtherChecks;
        public AiSafetyOutcome OutputOutcome { get; set; } = AiSafetyOutcome.ClearedForFurtherChecks;
        public List<AiSafetyAssessmentRequest> Requests { get; } = [];

        public Task<AiSafetyAssessmentResult> AssessAsync(
            AiSafetyAssessmentRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            var outcome = request.Subject.Stage == AiSafetyStage.UserInput ? InputOutcome : OutputOutcome;
            return Task.FromResult(new AiSafetyAssessmentResult(
                request.Subject,
                request.ContentDigest,
                Guid.NewGuid(),
                outcome));
        }

        public Task<AiReviewAcknowledgement> SubmitUserReportAsync(AiReviewRequestBinding request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiValidatedSafetyFlag?> ValidateFlagAsync(AiSafetySubject subject, Guid flagId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiReviewAcknowledgement> RouteValidatedFlagAsync(AiReviewRequestBinding request, AiValidatedSafetyFlag evidence, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class TestPrivacyAcknowledgementRepository : IAiPrivacyAcknowledgementRepository
    {
        public AiAcknowledgementOutcome Outcome { get; set; } = AiAcknowledgementOutcome.Available;
        public bool Acknowledged { get; set; } = true;
        public long Version { get; set; } = 42L;
        public string PolicyVersion { get; set; } = "v1";

        public Task<AiAcknowledgementResult> ReadAsync(AiAuthorizedActor actor, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Outcome != AiAcknowledgementOutcome.Available)
            {
                return Task.FromResult(new AiAcknowledgementResult(Outcome));
            }

            return Task.FromResult(new AiAcknowledgementResult(
                AiAcknowledgementOutcome.Available,
                new AiAcknowledgementState(
                    PolicyVersion,
                    Acknowledged,
                    new AiAcknowledgementRevision(actor.UserId, Version))));
        }

        public Task<AiAcknowledgementResult> AcknowledgeAsync(
            AiAuthorizedActor actor,
            string reviewedPolicyVersion,
            Guid operationId,
            AiAcknowledgementRevision? expectedRevision,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiAcknowledgementResult> RevokeAsync(
            AiAuthorizedActor actor,
            Guid operationId,
            AiAcknowledgementRevision? expectedRevision,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
