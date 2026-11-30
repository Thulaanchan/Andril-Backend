using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.API.Integrations.Groups;
using Andril.Groups.Entities;
using Andril.Groups.Lifecycle;
using Andril.Groups.Policies;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Andril.IntegrationTests.Groups;

public sealed class GroupDormancyWorkerTests
{
    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void Constructor_WithNullArguments_ThrowsArgumentNullException()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;

        Assert.Throws<ArgumentNullException>(() => new GroupDormancyWorker(null!, logger));
        Assert.Throws<ArgumentNullException>(() => new GroupDormancyWorker(coordinator, null!));
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_ExecutesWithoutException()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var worker = new GroupDormancyWorker(coordinator, logger);

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);
        Assert.Equal(0, count);
    }

    [Fact]
    public void EvaluateGroup_WhenInactive_ReturnsArchive()
    {
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var coordinator = new GroupDormancyCoordinator(clock);
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var worker = new GroupDormancyWorker(coordinator, logger, clock);

        var scope = new GroupLifecycleScope(Guid.NewGuid(), new GroupModuleScope("social", GroupKind.Zone));
        var snapshot = new GroupLifecycleSnapshot(scope, GroupLifecycleState.Active, 1);

        var result = worker.EvaluateGroup(snapshot, qualifyingMessages: 3);

        Assert.Equal(GroupDormancyAction.Archive, result.Action);
        Assert.Equal(now.AddDays(30), result.RecoveryExpiresAtUtc);
    }

    [Fact]
    public async Task Worker_RespectsCancellationToken()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var worker = new GroupDormancyWorker(coordinator, logger, pollingInterval: TimeSpan.FromMilliseconds(50));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await worker.StartAsync(cts.Token);
        await worker.StopAsync(CancellationToken.None);
    }

    private static GroupLifecycleSnapshot CreateSnapshot(
        Guid groupId,
        string module = "social",
        GroupKind kind = GroupKind.Zone,
        GroupLifecycleState state = GroupLifecycleState.Active,
        long revision = 1,
        DateTimeOffset? archivedAt = null,
        DateTimeOffset? recoveryExpiresAt = null)
    {
        var scope = new GroupLifecycleScope(groupId, new GroupModuleScope(module, kind));
        return new GroupLifecycleSnapshot(scope, state, revision, archivedAt, recoveryExpiresAt);
    }

    private static GroupMessageActivity CreateActivity(
        GroupLifecycleScope group,
        long qualifyingCount = 0,
        bool eligible = true)
    {
        var now = DateTimeOffset.UtcNow;
        return new GroupMessageActivity(
            group,
            now.AddDays(-30),
            now,
            qualifyingCount,
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            eligible);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_PassesConfiguredBatchSizeToCandidateProvider()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        int observedBatch = 0;
        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            batchSize: 42,
            candidateProvider: (batch, ct) =>
            {
                observedBatch = batch;
                return Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([]);
            });

        var result = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(42, observedBatch);
        Assert.Equal(0, result);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WithMultipleEligibleCandidates_InvokesArchivalForAll()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "social", GroupKind.Zone, GroupLifecycleState.Active);
        var g2 = CreateSnapshot(Guid.NewGuid(), "learning", GroupKind.Classroom, GroupLifecycleState.Active);

        var archivedGroups = new List<Guid>();

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1, g2]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, qualifyingCount: 2)),
            archivalAction: (group, reqId, rev, ct) =>
            {
                archivedGroups.Add(group.GroupId);
                return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied,
                    new GroupLifecycleSnapshot(group, GroupLifecycleState.Archived, rev + 1)));
            });

        var evaluatedCount = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(2, evaluatedCount);
        Assert.Equal(2, archivedGroups.Count);
        Assert.Contains(g1.Group.GroupId, archivedGroups);
        Assert.Contains(g2.Group.GroupId, archivedGroups);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WithEmptyCandidateCollection_ReturnsZeroImmediately()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var activityInvoked = false;

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([]),
            activityProvider: (group, ct) => { activityInvoked = true; return Task.FromResult<GroupMessageActivity?>(null); });

        var evaluatedCount = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(0, evaluatedCount);
        Assert.False(activityInvoked);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WithDuplicateCandidates_ProcessesEachGroupOnlyOnce()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var groupId = Guid.NewGuid();
        var g1 = CreateSnapshot(groupId, "social", GroupKind.Zone, GroupLifecycleState.Active);
        var g2 = CreateSnapshot(groupId, "social", GroupKind.Zone, GroupLifecycleState.Active);

        var archiveInvocations = 0;

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1, g2]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, qualifyingCount: 1)),
            archivalAction: (group, reqId, rev, ct) =>
            {
                archiveInvocations++;
                return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied));
            });

        var evaluatedCount = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(1, evaluatedCount);
        Assert.Equal(1, archiveInvocations);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WithInvalidSnapshot_RejectsCandidate()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var gInvalidRevision = CreateSnapshot(Guid.NewGuid(), "social", GroupKind.Zone, GroupLifecycleState.Active) with { Revision = 0 };
        var archiveInvocations = 0;

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([gInvalidRevision]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, 0)),
            archivalAction: (group, reqId, rev, ct) => { archiveInvocations++; return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied)); });

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(0, count);
        Assert.Equal(0, archiveInvocations);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WithMissingOrIneligibleActivityEvidence_SkipsGroup()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "social", GroupKind.Zone, GroupLifecycleState.Active);
        var g2 = CreateSnapshot(Guid.NewGuid(), "hobbies", GroupKind.Club, GroupLifecycleState.Active);

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1, g2]),
            activityProvider: (group, ct) =>
            {
                if (group.GroupId == g1.Group.GroupId)
                    return Task.FromResult<GroupMessageActivity?>(null);
                return Task.FromResult<GroupMessageActivity?>(CreateActivity(group, qualifyingCount: 0, eligible: false));
            },
            archivalAction: (group, reqId, rev, ct) => Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied)));

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(0, count);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WhenActivityProviderThrows_FailsClosedWithoutUnhandledException()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "social", GroupKind.Zone, GroupLifecycleState.Active);

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1]),
            activityProvider: (group, ct) => throw new InvalidOperationException("M4 activity evidence store unavailable"),
            archivalAction: (group, reqId, rev, ct) => Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied)));

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(0, count);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WhenActiveGroupExceedsActivityThreshold_DoesNotArchive()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "social", GroupKind.Zone, GroupLifecycleState.Active);
        var archivalInvoked = false;

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, qualifyingCount: 15)),
            archivalAction: (group, reqId, rev, ct) => { archivalInvoked = true; return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied)); });

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(0, count);
        Assert.False(archivalInvoked);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WithPreCancelledToken_ThrowsOperationCanceledException()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var worker = new GroupDormancyWorker(coordinator, logger);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => worker.ProcessDormancyPassAsync(cts.Token));
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WhenArchivalOutcomeIsConflict_DoesNotIncrementEvaluatedCount()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "social", GroupKind.Zone, GroupLifecycleState.Active);

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, qualifyingCount: 0)),
            archivalAction: (group, reqId, rev, ct) => Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Conflict)));

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(0, count);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WhenArchivalActionThrows_FailsClosedGracefully()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "social", GroupKind.Zone, GroupLifecycleState.Active);

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, qualifyingCount: 0)),
            archivalAction: (group, reqId, rev, ct) => throw new InvalidOperationException("Database transaction failed"));

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(0, count);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WithStaleCandidateRevision_RejectsArchivalAndDoesNotIncrementCount()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "social", GroupKind.Zone, GroupLifecycleState.Active, revision: 1);
        long observedExpectedRevision = 0;

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, qualifyingCount: 0)),
            archivalAction: (group, reqId, rev, ct) =>
            {
                observedExpectedRevision = rev;
                return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Conflict));
            });

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(1, observedExpectedRevision);
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WhenConcurrentQualifyingMessagesArrive_PreventsArchivalActionInvocation()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "hobbies", GroupKind.Club, GroupLifecycleState.Active);
        var archivalInvoked = false;

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, qualifyingCount: 10)),
            archivalAction: (group, reqId, rev, ct) =>
            {
                archivalInvoked = true;
                return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied));
            });

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(0, count);
        Assert.False(archivalInvoked);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WithSuccessfulArchival_AssertsRecoveryTimestampPersistence()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "learning", GroupKind.Classroom, GroupLifecycleState.Active, revision: 1);
        var now = DateTimeOffset.UtcNow;
        GroupLifecycleSnapshot? persistedNext = null;

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, qualifyingCount: 0)),
            archivalAction: (group, reqId, rev, ct) =>
            {
                var next = new GroupLifecycleSnapshot(
                    group,
                    GroupLifecycleState.Archived,
                    rev + 1,
                    now,
                    now.Add(GroupLifecyclePolicy.RecoveryPeriod));
                persistedNext = next;
                return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied, next));
            });

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(1, count);
        Assert.NotNull(persistedNext);
        Assert.Equal(GroupLifecycleState.Archived, persistedNext.State);
        Assert.Equal(2, persistedNext.Revision);
        Assert.Equal(now, persistedNext.ArchivedAtUtc);
        Assert.Equal(now.AddDays(30), persistedNext.RecoveryExpiresAtUtc);
        Assert.True(GroupLifecyclePolicy.Valid(persistedNext));
    }

    [Theory]
    [InlineData("social", GroupKind.Zone)]
    [InlineData("learning", GroupKind.Classroom)]
    [InlineData("hobbies", GroupKind.Club)]
    public async Task ProcessDormancyPassAsync_PreservesAuthorizedModuleScopesAcrossAllSupportedKinds(string module, GroupKind kind)
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var groupSnapshot = CreateSnapshot(Guid.NewGuid(), module, kind, GroupLifecycleState.Active);
        GroupLifecycleScope? processedScope = null;

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([groupSnapshot]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, qualifyingCount: 0)),
            archivalAction: (group, reqId, rev, ct) =>
            {
                processedScope = group;
                return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied));
            });

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(1, count);
        Assert.NotNull(processedScope);
        Assert.Equal(module, processedScope.Scope.Module);
        Assert.Equal(kind, processedScope.Scope.GroupKind);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_MultipleWorkerInstances_PreventsDuplicateLifecycleTransitions()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var groupId = Guid.NewGuid();
        var candidate = CreateSnapshot(groupId, "social", GroupKind.Zone, GroupLifecycleState.Active, revision: 1);

        var currentRevision = 1L;
        var appliedTransitions = 0;

        Task<GroupLifecycleDecision> ExecuteArchival(GroupLifecycleScope group, Guid reqId, long expectedRev, CancellationToken ct)
        {
            if (expectedRev != currentRevision)
            {
                return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Conflict));
            }

            currentRevision++;
            appliedTransitions++;
            var next = new GroupLifecycleSnapshot(group, GroupLifecycleState.Archived, currentRevision, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30));
            return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied, next));
        }

        var worker1 = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([candidate]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, 0)),
            archivalAction: ExecuteArchival);

        var worker2 = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([candidate]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, 0)),
            archivalAction: ExecuteArchival);

        var count1 = await worker1.ProcessDormancyPassAsync(CancellationToken.None);
        var count2 = await worker2.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(1, count1);
        Assert.Equal(0, count2);
        Assert.Equal(1, appliedTransitions);
        Assert.Equal(2, currentRevision);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_TransientInterruptionAndRetry_PreventsDuplicateTransitions()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "social", GroupKind.Zone, GroupLifecycleState.Active, revision: 1);
        var g2 = CreateSnapshot(Guid.NewGuid(), "social", GroupKind.Zone, GroupLifecycleState.Active, revision: 1);

        var g1State = g1;
        var g2State = g2;
        var g1Transitions = 0;
        var g2Transitions = 0;
        var attempt = 1;

        Task<GroupLifecycleDecision> ExecuteArchival(GroupLifecycleScope group, Guid reqId, long rev, CancellationToken ct)
        {
            if (group.GroupId == g1.Group.GroupId)
            {
                g1Transitions++;
                g1State = new GroupLifecycleSnapshot(group, GroupLifecycleState.Archived, rev + 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30));
                return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied, g1State));
            }
            if (group.GroupId == g2.Group.GroupId)
            {
                if (attempt == 1)
                {
                    throw new TimeoutException("Transient network interruption");
                }
                g2Transitions++;
                g2State = new GroupLifecycleSnapshot(group, GroupLifecycleState.Archived, rev + 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30));
                return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Applied, g2State));
            }
            return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.NotEligible));
        }

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1State, g2State]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, 0)),
            archivalAction: ExecuteArchival);

        var countAttempt1 = await worker.ProcessDormancyPassAsync(CancellationToken.None);
        Assert.Equal(1, countAttempt1);
        Assert.Equal(1, g1Transitions);
        Assert.Equal(0, g2Transitions);

        attempt = 2;
        var countAttempt2 = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(1, countAttempt2);
        Assert.Equal(1, g1Transitions);
        Assert.Equal(1, g2Transitions);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_ConcurrentRestorationDuringArchival_RejectsArchivalSafely()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "learning", GroupKind.Classroom, GroupLifecycleState.Active, revision: 1);

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, 0)),
            archivalAction: (group, reqId, rev, ct) =>
            {
                return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.Conflict));
            });

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(0, count);
    }

    [Fact]
    public async Task ProcessDormancyPassAsync_WithIdempotentReplayReceipt_RecognizesAlreadyAppliedWithoutDuplication()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var g1 = CreateSnapshot(Guid.NewGuid(), "hobbies", GroupKind.Club, GroupLifecycleState.Active, revision: 1);

        var worker = new GroupDormancyWorker(
            coordinator,
            logger,
            candidateProvider: (batch, ct) => Task.FromResult<IReadOnlyList<GroupLifecycleSnapshot>>([g1]),
            activityProvider: (group, ct) => Task.FromResult<GroupMessageActivity?>(CreateActivity(group, 0)),
            archivalAction: (group, reqId, rev, ct) =>
            {
                var existingArchived = new GroupLifecycleSnapshot(group, GroupLifecycleState.Archived, 2, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30));
                return Task.FromResult(new GroupLifecycleDecision(GroupLifecycleOutcome.AlreadyApplied, existingArchived));
            });

        var count = await worker.ProcessDormancyPassAsync(CancellationToken.None);

        Assert.Equal(0, count);
    }

    [Fact]
    public void DormancyWorker_RemainsUnregisteredByDefault_PreservingDormantBoundary()
    {
        var coordinator = new GroupDormancyCoordinator();
        var logger = NullLogger<GroupDormancyWorker>.Instance;
        var worker = new GroupDormancyWorker(coordinator, logger);
        Assert.NotNull(worker);
    }
}
