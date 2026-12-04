using Andril.Common.Moderation;
using Xunit;

namespace Andril.UnitTests.Moderation;

public sealed class ModerationCaseCoordinationServiceTests
{
    private static readonly Guid ReviewerAccountId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid AssigneeAccountId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid ReporterProfileId = Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc");
    private static readonly Guid ReportedResourceId = Guid.Parse("dddddddd-dddd-4ddd-8ddd-dddddddddddd");
    private static readonly Guid ReportId = Guid.Parse("eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee");
    private static readonly Guid CaseId = Guid.Parse("ffffffff-ffff-4fff-8fff-ffffffffffff");
    private static readonly Guid GrantRevision = Guid.Parse("12345678-1234-4123-8123-123456789012");
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static ModerationReport CreateReport(string moduleScope = "learning", Guid? reportId = null) =>
        new(reportId ?? ReportId, ReporterProfileId, ReportedResourceId, "note", moduleScope, FixedUtc);

    private static ModerationCase CreateCase(string moduleScope = "learning", Guid? sourceReportId = null, Guid? caseId = null) =>
        new(caseId ?? CaseId, sourceReportId ?? ReportId, moduleScope, FixedUtc);

    [Fact]
    public async Task OpenBoundCaseAsync_Rejects_MissingPersistedReport()
    {
        var harness = new Harness();
        var sut = harness.CreateService();

        var result = await sut.OpenBoundCaseAsync(ReviewerAccountId, CreateReport(), CreateCase());

        Assert.False(result.Succeeded);
        Assert.Equal(ModerationCaseOutcome.ReportBindingMismatch, result.Outcome);
        Assert.Equal(0, harness.CaseRepository.OpenCalls);
    }

    [Fact]
    public async Task OpenBoundCaseAsync_Rejects_ReportBindingMismatch()
    {
        var harness = new Harness();
        var persistedReport = CreateReport("learning", ReportId);
        harness.ReportRepository.Store(persistedReport);

        var mismatchedCase = CreateCase("hobbies", ReportId);
        var sut = harness.CreateService();

        var result = await sut.OpenBoundCaseAsync(ReviewerAccountId, persistedReport, mismatchedCase);

        Assert.False(result.Succeeded);
        Assert.Equal(ModerationCaseOutcome.ReportBindingMismatch, result.Outcome);
        Assert.Equal(0, harness.CaseRepository.OpenCalls);
    }

    [Fact]
    public async Task OpenBoundCaseAsync_Denies_UnauthorizedReviewer_AndCrossModuleAccess()
    {
        var harness = new Harness();
        var report = CreateReport("social");
        var moderationCase = CreateCase("social");
        harness.ReportRepository.Store(report);
        harness.ReviewerAuthority.AuthorizedModuleScope = "learning";
        var sut = harness.CreateService();

        var result = await sut.OpenBoundCaseAsync(ReviewerAccountId, report, moderationCase);

        Assert.False(result.Succeeded);
        Assert.Equal(ModerationCaseOutcome.ReviewerUnauthorized, result.Outcome);
        Assert.Equal(0, harness.CaseRepository.OpenCalls);
    }

    [Fact]
    public async Task OpenBoundCaseAsync_ReturnsAuditUnavailable_WhenAuditFails()
    {
        var harness = new Harness();
        var report = CreateReport();
        var moderationCase = CreateCase();
        harness.ReportRepository.Store(report);
        harness.AuditWriter.ShouldSucceed = false;
        var sut = harness.CreateService();

        var result = await sut.OpenBoundCaseAsync(ReviewerAccountId, report, moderationCase);

        Assert.False(result.Succeeded);
        Assert.Equal(ModerationCaseOutcome.AuditUnavailable, result.Outcome);
    }

    [Fact]
    public async Task AssignReviewerAsync_IncrementsAssignmentRevision_AndDetectsConcurrentConflict()
    {
        var harness = new Harness();
        harness.SeedOpenCase("learning", assignedReviewerAccountId: ReviewerAccountId);
        var sut = harness.CreateService();

        var first = await sut.AssignReviewerAsync(
            ReviewerAccountId,
            CaseId,
            "learning",
            AssigneeAccountId,
            expectedCaseRevision: 1,
            expectedAssignmentRevision: 1);

        Assert.True(first.Succeeded);
        Assert.NotNull(first.Value);
        Assert.Equal(2, first.Value.CaseRevision);
        Assert.Equal(2, first.Value.AssignmentRevision);
        Assert.Equal(AssigneeAccountId, first.Value.AssignedReviewerAccountId);
        Assert.Contains(harness.AuditWriter.Entries, e => e.Action == ModerationCaseAction.AssignReviewer);

        var staleRetry = await sut.AssignReviewerAsync(
            ReviewerAccountId,
            CaseId,
            "learning",
            AssigneeAccountId,
            expectedCaseRevision: 1,
            expectedAssignmentRevision: 1);

        Assert.False(staleRetry.Succeeded);
        Assert.Equal(ModerationCaseOutcome.Conflict, staleRetry.Outcome);
    }

    [Fact]
    public async Task InspectEvidenceAsync_DetectsEvidenceRevisionConflict_WithoutCallingReader()
    {
        var harness = new Harness();
        harness.SeedOpenCase("learning", assignedReviewerAccountId: ReviewerAccountId, evidenceRevision: 3);
        var sut = harness.CreateService();

        var result = await sut.InspectEvidenceAsync(
            ReviewerAccountId,
            CaseId,
            "learning",
            expectedEvidenceRevision: 2);

        Assert.False(result.Succeeded);
        Assert.Equal(ModerationCaseOutcome.Conflict, result.Outcome);
        Assert.Null(result.Value);
        Assert.Equal(0, harness.EvidenceReader.ReadCalls);
    }

    [Fact]
    public async Task InspectEvidenceAsync_SuppressesDisclosure_WhenReviewerRevokedMidInspection()
    {
        var harness = new Harness();
        harness.SeedOpenCase("learning", assignedReviewerAccountId: ReviewerAccountId, evidenceRevision: 1);
        harness.EvidenceReader.OnBeforeReturn = () => harness.ReviewerAuthority.IsAuthorized = false;
        var sut = harness.CreateService();

        var result = await sut.InspectEvidenceAsync(
            ReviewerAccountId,
            CaseId,
            "learning",
            expectedEvidenceRevision: 1);

        Assert.False(result.Succeeded);
        Assert.Equal(ModerationCaseOutcome.ReviewerUnauthorized, result.Outcome);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task InspectEvidenceAsync_SuppressesDisclosure_WhenReassignedMidInspection()
    {
        var harness = new Harness();
        harness.SeedOpenCase("learning", assignedReviewerAccountId: ReviewerAccountId, evidenceRevision: 1);
        harness.EvidenceReader.OnBeforeReturn = () => harness.CaseRepository.ForceReassign(AssigneeAccountId);
        var sut = harness.CreateService();

        var result = await sut.InspectEvidenceAsync(
            ReviewerAccountId,
            CaseId,
            "learning",
            expectedEvidenceRevision: 1);

        Assert.False(result.Succeeded);
        Assert.Equal(ModerationCaseOutcome.ReviewerUnauthorized, result.Outcome);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task InspectEvidenceAsync_Succeeds_Audits_AndProducesNonDisclosingToString()
    {
        var harness = new Harness();
        harness.SeedOpenCase("learning", assignedReviewerAccountId: ReviewerAccountId, evidenceRevision: 1);
        var sut = harness.CreateService();

        var result = await sut.InspectEvidenceAsync(
            ReviewerAccountId,
            CaseId,
            "learning",
            expectedEvidenceRevision: 1);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Value);
        Assert.Equal("sha256:minimized-secret-digest", result.Value.MinimizedSummaryDigest);
        Assert.DoesNotContain("minimized-secret-digest", result.Value.ToString(), StringComparison.Ordinal);
        Assert.Contains(harness.AuditWriter.Entries, e => e.Action == ModerationCaseAction.InspectEvidence);
    }

    [Theory]
    [InlineData(99L, 1L, 1L)]
    [InlineData(1L, 99L, 1L)]
    [InlineData(1L, 1L, 99L)]
    public async Task RecordDecisionAsync_DetectsStaleRevisions(
        long expectedCaseRevision,
        long expectedAssignmentRevision,
        long expectedEvidenceRevision)
    {
        var harness = new Harness();
        harness.SeedOpenCase("learning", assignedReviewerAccountId: ReviewerAccountId, evidenceRevision: 1);
        var sut = harness.CreateService();

        var result = await sut.RecordDecisionAsync(
            ReviewerAccountId,
            CaseId,
            "learning",
            Guid.NewGuid(),
            ModerationCaseDecisionKind.NoViolation,
            expectedCaseRevision,
            expectedAssignmentRevision,
            expectedEvidenceRevision);

        Assert.False(result.Succeeded);
        Assert.Equal(ModerationCaseOutcome.Conflict, result.Outcome);
    }

    [Fact]
    public async Task RecordDecisionAsync_SucceedsOnce_AndRejectsClosedCase()
    {
        var harness = new Harness();
        harness.SeedOpenCase("learning", assignedReviewerAccountId: ReviewerAccountId, evidenceRevision: 1);
        var sut = harness.CreateService();

        var committed = await sut.RecordDecisionAsync(
            ReviewerAccountId,
            CaseId,
            "learning",
            Guid.NewGuid(),
            ModerationCaseDecisionKind.ContentRemoved,
            expectedCaseRevision: 1,
            expectedAssignmentRevision: 1,
            expectedEvidenceRevision: 1);

        Assert.True(committed.Succeeded);
        Assert.NotNull(committed.Value);
        Assert.Equal(ModerationCaseLifecycleState.Decided, committed.Value.State);
        Assert.Equal(ModerationCaseDecisionKind.ContentRemoved, committed.Value.DecisionKind);

        harness.CaseRepository.ForceClose();
        var closedAttempt = await sut.RecordDecisionAsync(
            ReviewerAccountId,
            CaseId,
            "learning",
            Guid.NewGuid(),
            ModerationCaseDecisionKind.AccountRestricted,
            expectedCaseRevision: committed.Value.CaseRevision,
            expectedAssignmentRevision: committed.Value.AssignmentRevision,
            expectedEvidenceRevision: committed.Value.EvidenceRevision);

        Assert.False(closedAttempt.Succeeded);
        Assert.Equal(ModerationCaseOutcome.Conflict, closedAttempt.Outcome);
    }

    [Fact]
    public async Task DenyAllDefaults_AlwaysFailClosed()
    {
        var moderationCase = CreateCase();
        var report = CreateReport();
        var record = new ModerationCaseRecord(moderationCase, ModerationCaseLifecycleState.Open, 1, 1, 1);

        var reviewerAuth = await new DenyAllModerationCaseReviewerAuthority().AuthorizeReviewerAsync(
            ReviewerAccountId,
            moderationCase,
            ModerationCaseAction.InspectMetadata);
        Assert.False(reviewerAuth.IsAuthorized);

        var caseRepo = new DenyAllModerationCaseRepository();
        var openResult = await caseRepo.OpenBoundCaseAsync(report, moderationCase);
        Assert.Equal(ModerationCaseOutcome.Denied, openResult.Outcome);
        Assert.Null(await caseRepo.GetCaseAsync(CaseId, "learning"));

        var evidenceResult = await new DenyAllModerationCaseEvidenceReader().ReadMinimizedEvidenceAsync(record, 1);
        Assert.Null(evidenceResult);

        var auditOk = await new DenyAllModerationCaseAuditWriter().RecordAuditAsync(
            new ModerationCaseAuditEntry(Guid.NewGuid(), CaseId, "learning", ReviewerAccountId, GrantRevision, ModerationCaseAction.InspectMetadata, 1, 1, null, FixedUtc));
        Assert.False(auditOk);
    }

    private sealed class Harness
    {
        public FakeReviewerAuthority ReviewerAuthority { get; } = new();
        public FakeModerationReportRepository ReportRepository { get; } = new();
        public FakeModerationCaseRepository CaseRepository { get; } = new();
        public FakeEvidenceReader EvidenceReader { get; } = new();
        public FakeAuditWriter AuditWriter { get; } = new();

        public ModerationCaseCoordinationService CreateService() =>
            new(ReviewerAuthority, CaseRepository, EvidenceReader, AuditWriter, ReportRepository);

        public void SeedOpenCase(string moduleScope, Guid? assignedReviewerAccountId = null, long evidenceRevision = 1)
        {
            var report = CreateReport(moduleScope);
            var moderationCase = CreateCase(moduleScope);
            ReportRepository.Store(report);
            CaseRepository.Seed(new ModerationCaseRecord(
                moderationCase,
                assignedReviewerAccountId.HasValue ? ModerationCaseLifecycleState.Assigned : ModerationCaseLifecycleState.Open,
                caseRevision: 1,
                assignmentRevision: 1,
                evidenceRevision: evidenceRevision,
                assignedReviewerAccountId: assignedReviewerAccountId));
        }
    }

    private sealed class FakeReviewerAuthority : IModerationCaseReviewerAuthority
    {
        public bool IsAuthorized { get; set; } = true;
        public string? AuthorizedModuleScope { get; set; }

        public Task<ModerationCaseReviewerAuthorization> AuthorizeReviewerAsync(
            Guid actorAccountId,
            ModerationCase moderationCase,
            ModerationCaseAction action,
            CancellationToken cancellationToken = default)
        {
            var moduleMatch = AuthorizedModuleScope is null || string.Equals(AuthorizedModuleScope, moderationCase.ModuleScope, StringComparison.Ordinal);
            return Task.FromResult(new ModerationCaseReviewerAuthorization(
                IsAuthorized && moduleMatch,
                actorAccountId,
                GrantRevision,
                moderationCase.ModuleScope,
                moderationCase.CaseId));
        }
    }

    private sealed class FakeModerationReportRepository : IModerationReportRepository
    {
        private readonly Dictionary<(Guid ReportId, string ModuleScope), ModerationReport> _reports = new();

        public void Store(ModerationReport report) => _reports[(report.ReportId, report.ModuleScope)] = report;

        public Task<ModerationReport?> FindByIdAsync(Guid reportId, string moduleScope, CancellationToken cancellationToken = default) =>
            Task.FromResult(_reports.TryGetValue((reportId, moduleScope), out var report) ? report : null);

        public Task AddAsync(ModerationReport report, CancellationToken cancellationToken = default)
        {
            Store(report);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeModerationCaseRepository : IModerationCaseRepository
    {
        private readonly Dictionary<(Guid CaseId, string ModuleScope), ModerationCaseRecord> _cases = new();

        public int OpenCalls { get; private set; }

        public void Seed(ModerationCaseRecord record) => _cases[(record.Case.CaseId, record.Case.ModuleScope)] = record;

        public void ForceReassign(Guid newReviewer)
        {
            foreach (var key in _cases.Keys.ToList())
            {
                var current = _cases[key];
                _cases[key] = new ModerationCaseRecord(
                    current.Case,
                    current.State,
                    current.CaseRevision + 1,
                    current.AssignmentRevision + 1,
                    current.EvidenceRevision,
                    assignedReviewerAccountId: newReviewer,
                    decisionId: current.DecisionId,
                    decisionKind: current.DecisionKind,
                    decisionActorAccountId: current.DecisionActorAccountId,
                    decidedAtUtc: current.DecidedAtUtc);
            }
        }

        public void ForceClose()
        {
            foreach (var key in _cases.Keys.ToList())
            {
                var current = _cases[key];
                _cases[key] = new ModerationCaseRecord(
                    current.Case,
                    ModerationCaseLifecycleState.Closed,
                    current.CaseRevision + 1,
                    current.AssignmentRevision,
                    current.EvidenceRevision,
                    assignedReviewerAccountId: current.AssignedReviewerAccountId,
                    decisionId: current.DecisionId,
                    decisionKind: current.DecisionKind,
                    decisionActorAccountId: current.DecisionActorAccountId,
                    decidedAtUtc: current.DecidedAtUtc);
            }
        }

        public Task<ModerationCaseOperationResult<ModerationCaseRecord>> OpenBoundCaseAsync(
            ModerationReport sourceReport,
            ModerationCase moderationCase,
            CancellationToken cancellationToken = default)
        {
            OpenCalls++;
            var record = new ModerationCaseRecord(moderationCase, ModerationCaseLifecycleState.Open, 1, 1, 1);
            Seed(record);
            return Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Success, record));
        }

        public Task<ModerationCaseRecord?> GetCaseAsync(Guid caseId, string moduleScope, CancellationToken cancellationToken = default) =>
            Task.FromResult(_cases.TryGetValue((caseId, moduleScope), out var record) ? record : null);

        public Task<ModerationCaseOperationResult<ModerationCaseRecord>> TryAssignReviewerAsync(
            Guid caseId,
            string moduleScope,
            Guid reviewerAccountId,
            long expectedCaseRevision,
            long expectedAssignmentRevision,
            CancellationToken cancellationToken = default)
        {
            if (!_cases.TryGetValue((caseId, moduleScope), out var current)
                || current.CaseRevision != expectedCaseRevision
                || current.AssignmentRevision != expectedAssignmentRevision
                || current.State is ModerationCaseLifecycleState.Decided or ModerationCaseLifecycleState.Closed)
            {
                return Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Conflict));
            }

            var updated = new ModerationCaseRecord(
                current.Case,
                ModerationCaseLifecycleState.Assigned,
                current.CaseRevision + 1,
                current.AssignmentRevision + 1,
                current.EvidenceRevision,
                assignedReviewerAccountId: reviewerAccountId);
            Seed(updated);
            return Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Success, updated));
        }

        public Task<ModerationCaseOperationResult<ModerationCaseRecord>> TryRecordDecisionAsync(
            Guid caseId,
            string moduleScope,
            Guid decisionId,
            ModerationCaseDecisionKind decisionKind,
            Guid reviewerAccountId,
            long expectedCaseRevision,
            long expectedAssignmentRevision,
            long expectedEvidenceRevision,
            DateTimeOffset decidedAtUtc,
            CancellationToken cancellationToken = default)
        {
            if (!_cases.TryGetValue((caseId, moduleScope), out var current)
                || current.CaseRevision != expectedCaseRevision
                || current.AssignmentRevision != expectedAssignmentRevision
                || current.EvidenceRevision != expectedEvidenceRevision
                || current.State is ModerationCaseLifecycleState.Decided or ModerationCaseLifecycleState.Closed)
            {
                return Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Conflict));
            }

            var updated = new ModerationCaseRecord(
                current.Case,
                ModerationCaseLifecycleState.Decided,
                current.CaseRevision + 1,
                current.AssignmentRevision,
                current.EvidenceRevision,
                assignedReviewerAccountId: current.AssignedReviewerAccountId,
                decisionId: decisionId,
                decisionKind: decisionKind,
                decisionActorAccountId: reviewerAccountId,
                decidedAtUtc: decidedAtUtc);
            Seed(updated);
            return Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Success, updated));
        }
    }

    private sealed class FakeEvidenceReader : IModerationCaseEvidenceReader
    {
        public int ReadCalls { get; private set; }
        public Action? OnBeforeReturn { get; set; }

        public Task<ModerationCaseMinimizedEvidence?> ReadMinimizedEvidenceAsync(
            ModerationCaseRecord moderationCase,
            long expectedEvidenceRevision,
            CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            OnBeforeReturn?.Invoke();
            if (moderationCase.EvidenceRevision != expectedEvidenceRevision)
                return Task.FromResult<ModerationCaseMinimizedEvidence?>(null);

            return Task.FromResult<ModerationCaseMinimizedEvidence?>(
                new ModerationCaseMinimizedEvidence(
                    moderationCase.Case.CaseId,
                    moderationCase.Case.SourceReportId,
                    moderationCase.Case.ModuleScope,
                    expectedEvidenceRevision,
                    "note",
                    "sha256:minimized-secret-digest",
                    FixedUtc));
        }
    }

    private sealed class FakeAuditWriter : IModerationCaseAuditWriter
    {
        public bool ShouldSucceed { get; set; } = true;
        public List<ModerationCaseAuditEntry> Entries { get; } = [];

        public Task<bool> RecordAuditAsync(ModerationCaseAuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (!ShouldSucceed)
                return Task.FromResult(false);

            Entries.Add(entry);
            return Task.FromResult(true);
        }
    }
}
