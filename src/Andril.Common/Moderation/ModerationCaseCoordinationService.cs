using System;
using System.Threading;
using System.Threading.Tasks;

namespace Andril.Common.Moderation;

/// <summary>
/// Canonical M5 moderation case authority coordinator.
/// Enforces report-to-case binding, module-scoped ownership, M2 reviewer eligibility separation
/// from ordinary admin permissions, independent case/assignment/evidence revisions, concurrent
/// reassignment protection, revocation-safe minimized evidence disclosure, mandatory auditing,
/// and transactional decision conflict detection.
/// </summary>
public sealed class ModerationCaseCoordinationService
{
    private readonly IModerationCaseReviewerAuthority _reviewerAuthority;
    private readonly IModerationCaseRepository _caseRepository;
    private readonly IModerationCaseEvidenceReader _evidenceReader;
    private readonly IModerationCaseAuditWriter _auditWriter;
    private readonly IModerationReportRepository _reportRepository;
    private readonly TimeProvider _clock;

    public ModerationCaseCoordinationService(
        IModerationCaseReviewerAuthority reviewerAuthority,
        IModerationCaseRepository caseRepository,
        IModerationCaseEvidenceReader evidenceReader,
        IModerationCaseAuditWriter auditWriter,
        IModerationReportRepository reportRepository,
        TimeProvider? clock = null)
    {
        _reviewerAuthority = reviewerAuthority ?? throw new ArgumentNullException(nameof(reviewerAuthority));
        _caseRepository = caseRepository ?? throw new ArgumentNullException(nameof(caseRepository));
        _evidenceReader = evidenceReader ?? throw new ArgumentNullException(nameof(evidenceReader));
        _auditWriter = auditWriter ?? throw new ArgumentNullException(nameof(auditWriter));
        _reportRepository = reportRepository ?? throw new ArgumentNullException(nameof(reportRepository));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<ModerationCaseOperationResult<ModerationCaseRecord>> OpenBoundCaseAsync(
        Guid actorAccountId,
        ModerationReport sourceReport,
        ModerationCase moderationCase,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<bool>>? verifyCurrentSessionBeforeCommit = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (actorAccountId == Guid.Empty || sourceReport is null || moderationCase is null)
        {
            return new(ModerationCaseOutcome.InvalidRequest);
        }

        if (moderationCase.SourceReportId != sourceReport.ReportId ||
            !string.Equals(moderationCase.ModuleScope, sourceReport.ModuleScope, StringComparison.Ordinal))
        {
            return new(ModerationCaseOutcome.ReportBindingMismatch);
        }

        var persistedReport = await _reportRepository.FindByIdAsync(
            sourceReport.ReportId,
            sourceReport.ModuleScope,
            cancellationToken);
        if (!ReportsMatch(persistedReport, sourceReport))
        {
            return new(ModerationCaseOutcome.ReportBindingMismatch);
        }

        var auth = await AuthorizeAsync(actorAccountId, moderationCase, ModerationCaseAction.AssignReviewer, cancellationToken);
        if (auth is null)
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        if (verifyCurrentSessionBeforeCommit is not null &&
            !await verifyCurrentSessionBeforeCommit(cancellationToken))
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        var result = await _caseRepository.OpenBoundCaseAsync(persistedReport!, moderationCase, cancellationToken);
        if (!result.Succeeded || result.Value is null)
        {
            return result;
        }

        if (!ValidateRecordBinding(result.Value, moderationCase.CaseId, moderationCase.ModuleScope) ||
            result.Value.Case.SourceReportId != persistedReport!.ReportId)
        {
            return new(ModerationCaseOutcome.ReportBindingMismatch);
        }

        if (!await WriteAuditAsync(result.Value, actorAccountId, auth.ReviewerGrantRevision, ModerationCaseAction.AssignReviewer, null, cancellationToken))
        {
            return new(ModerationCaseOutcome.AuditUnavailable);
        }

        return result;
    }

    public async Task<ModerationCaseOperationResult<ModerationCaseRecord>> AssignReviewerAsync(
        Guid actorAccountId,
        Guid caseId,
        string moduleScope,
        Guid assigneeReviewerAccountId,
        long expectedCaseRevision,
        long expectedAssignmentRevision,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<bool>>? verifyCurrentSessionBeforeCommit = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsValidScopeAndRevisions(actorAccountId, caseId, moduleScope, expectedCaseRevision, expectedAssignmentRevision) ||
            assigneeReviewerAccountId == Guid.Empty)
        {
            return new(ModerationCaseOutcome.InvalidRequest);
        }

        var current = await _caseRepository.GetCaseAsync(caseId, moduleScope, cancellationToken);
        if (!ValidateRecordBinding(current, caseId, moduleScope))
        {
            return new(ModerationCaseOutcome.Denied);
        }

        if (current!.State == ModerationCaseLifecycleState.Closed)
        {
            return new(ModerationCaseOutcome.Conflict);
        }

        if (current.CaseRevision != expectedCaseRevision || current.AssignmentRevision != expectedAssignmentRevision)
        {
            return new(ModerationCaseOutcome.Conflict);
        }

        var actorAuth = await AuthorizeAsync(actorAccountId, current.Case, ModerationCaseAction.AssignReviewer, cancellationToken);
        if (actorAuth is null)
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        var assigneeAuth = await AuthorizeAsync(assigneeReviewerAccountId, current.Case, ModerationCaseAction.InspectMetadata, cancellationToken);
        if (assigneeAuth is null)
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        if (verifyCurrentSessionBeforeCommit is not null &&
            !await verifyCurrentSessionBeforeCommit(cancellationToken))
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        var result = await _caseRepository.TryAssignReviewerAsync(
            caseId,
            moduleScope,
            assigneeReviewerAccountId,
            expectedCaseRevision,
            expectedAssignmentRevision,
            cancellationToken);

        if (!result.Succeeded || result.Value is null)
        {
            return result;
        }

        if (!ValidateRecordBinding(result.Value, caseId, moduleScope) ||
            result.Value.AssignedReviewerAccountId != assigneeReviewerAccountId)
        {
            return new(ModerationCaseOutcome.Conflict);
        }

        if (!await WriteAuditAsync(result.Value, actorAccountId, actorAuth.ReviewerGrantRevision, ModerationCaseAction.AssignReviewer, null, cancellationToken))
        {
            return new(ModerationCaseOutcome.AuditUnavailable);
        }

        return result;
    }

    public async Task<ModerationCaseOperationResult<ModerationCaseMinimizedEvidence>> InspectEvidenceAsync(
        Guid actorAccountId,
        Guid caseId,
        string moduleScope,
        long expectedEvidenceRevision,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (actorAccountId == Guid.Empty || caseId == Guid.Empty || !IsSupportedModule(moduleScope) || expectedEvidenceRevision <= 0)
        {
            return new(ModerationCaseOutcome.InvalidRequest);
        }

        var current = await _caseRepository.GetCaseAsync(caseId, moduleScope, cancellationToken);
        if (!ValidateRecordBinding(current, caseId, moduleScope))
        {
            return new(ModerationCaseOutcome.Denied);
        }

        if (current!.State == ModerationCaseLifecycleState.Closed)
        {
            return new(ModerationCaseOutcome.Denied);
        }

        if (current.AssignedReviewerAccountId != actorAccountId)
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        if (current.EvidenceRevision != expectedEvidenceRevision)
        {
            return new(ModerationCaseOutcome.Conflict);
        }

        var initialAuth = await AuthorizeAsync(actorAccountId, current.Case, ModerationCaseAction.InspectEvidence, cancellationToken);
        if (initialAuth is null)
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        var evidence = await _evidenceReader.ReadMinimizedEvidenceAsync(current, expectedEvidenceRevision, cancellationToken);
        if (evidence is null ||
            evidence.CaseId != current.Case.CaseId ||
            evidence.SourceReportId != current.Case.SourceReportId ||
            !string.Equals(evidence.ModuleScope, current.Case.ModuleScope, StringComparison.Ordinal) ||
            evidence.EvidenceRevision != expectedEvidenceRevision ||
            string.IsNullOrWhiteSpace(evidence.MinimizedSummaryDigest))
        {
            return new(ModerationCaseOutcome.Denied);
        }

        // Revocation-safe check before disclosure: reverify M2 reviewer grant and case assignment/revisions
        var verifiedAuth = await AuthorizeAsync(actorAccountId, current.Case, ModerationCaseAction.InspectEvidence, cancellationToken);
        if (verifiedAuth is null)
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        var refreshed = await _caseRepository.GetCaseAsync(caseId, moduleScope, cancellationToken);
        if (!ValidateRecordBinding(refreshed, caseId, moduleScope) ||
            refreshed!.State == ModerationCaseLifecycleState.Closed ||
            refreshed.AssignedReviewerAccountId != actorAccountId)
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        if (refreshed.CaseRevision != current.CaseRevision ||
            refreshed.AssignmentRevision != current.AssignmentRevision ||
            refreshed.EvidenceRevision != expectedEvidenceRevision)
        {
            return new(ModerationCaseOutcome.Conflict);
        }

        if (!await WriteAuditAsync(refreshed, actorAccountId, verifiedAuth.ReviewerGrantRevision, ModerationCaseAction.InspectEvidence, expectedEvidenceRevision, cancellationToken))
        {
            return new(ModerationCaseOutcome.AuditUnavailable);
        }

        return new(ModerationCaseOutcome.Success, evidence);
    }

    public async Task<ModerationCaseOperationResult<ModerationCaseRecord>> RecordDecisionAsync(
        Guid actorAccountId,
        Guid caseId,
        string moduleScope,
        Guid decisionId,
        ModerationCaseDecisionKind decisionKind,
        long expectedCaseRevision,
        long expectedAssignmentRevision,
        long expectedEvidenceRevision,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<bool>>? verifyCurrentSessionBeforeCommit = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsValidScopeAndRevisions(actorAccountId, caseId, moduleScope, expectedCaseRevision, expectedAssignmentRevision) ||
            decisionId == Guid.Empty ||
            !Enum.IsDefined(decisionKind) ||
            expectedEvidenceRevision <= 0)
        {
            return new(ModerationCaseOutcome.InvalidRequest);
        }

        var current = await _caseRepository.GetCaseAsync(caseId, moduleScope, cancellationToken);
        if (!ValidateRecordBinding(current, caseId, moduleScope))
        {
            return new(ModerationCaseOutcome.Denied);
        }

        if (current!.State != ModerationCaseLifecycleState.Assigned)
        {
            return new(ModerationCaseOutcome.Conflict);
        }

        if (current.AssignedReviewerAccountId != actorAccountId)
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        if (current.CaseRevision != expectedCaseRevision ||
            current.AssignmentRevision != expectedAssignmentRevision ||
            current.EvidenceRevision != expectedEvidenceRevision)
        {
            return new(ModerationCaseOutcome.Conflict);
        }

        var auth = await AuthorizeAsync(actorAccountId, current.Case, ModerationCaseAction.RecordDecision, cancellationToken);
        if (auth is null)
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        if (verifyCurrentSessionBeforeCommit is not null &&
            !await verifyCurrentSessionBeforeCommit(cancellationToken))
        {
            return new(ModerationCaseOutcome.ReviewerUnauthorized);
        }

        var result = await _caseRepository.TryRecordDecisionAsync(
            caseId,
            moduleScope,
            decisionId,
            decisionKind,
            actorAccountId,
            expectedCaseRevision,
            expectedAssignmentRevision,
            expectedEvidenceRevision,
            _clock.GetUtcNow(),
            cancellationToken);

        if (!result.Succeeded || result.Value is null)
        {
            return result;
        }

        if (!ValidateRecordBinding(result.Value, caseId, moduleScope) ||
            result.Value.DecisionId != decisionId ||
            result.Value.DecisionActorAccountId != actorAccountId)
        {
            return new(ModerationCaseOutcome.Conflict);
        }

        if (!await WriteAuditAsync(result.Value, actorAccountId, auth.ReviewerGrantRevision, ModerationCaseAction.RecordDecision, expectedEvidenceRevision, cancellationToken))
        {
            return new(ModerationCaseOutcome.AuditUnavailable);
        }

        return result;
    }

    private async Task<ModerationCaseReviewerAuthorization?> AuthorizeAsync(
        Guid actorAccountId,
        ModerationCase moderationCase,
        ModerationCaseAction action,
        CancellationToken cancellationToken)
    {
        var auth = await _reviewerAuthority.AuthorizeReviewerAsync(actorAccountId, moderationCase, action, cancellationToken);
        if (auth is null ||
            !auth.IsAuthorized ||
            auth.ReviewerAccountId != actorAccountId ||
            auth.ReviewerGrantRevision == Guid.Empty ||
            auth.CaseId != moderationCase.CaseId ||
            !string.Equals(auth.ModuleScope, moderationCase.ModuleScope, StringComparison.Ordinal))
        {
            return null;
        }

        return auth;
    }

    private Task<bool> WriteAuditAsync(
        ModerationCaseRecord record,
        Guid actorAccountId,
        Guid grantRevision,
        ModerationCaseAction action,
        long? evidenceRevision,
        CancellationToken cancellationToken) =>
        _auditWriter.RecordAuditAsync(
            new ModerationCaseAuditEntry(
                Guid.NewGuid(),
                record.Case.CaseId,
                record.Case.ModuleScope,
                actorAccountId,
                grantRevision,
                action,
                record.CaseRevision,
                record.AssignmentRevision,
                evidenceRevision,
                _clock.GetUtcNow()),
            cancellationToken);

    private static bool ValidateRecordBinding(ModerationCaseRecord? record, Guid caseId, string moduleScope) =>
        record is not null &&
        record.Case.CaseId == caseId &&
        string.Equals(record.Case.ModuleScope, moduleScope, StringComparison.Ordinal);

    private static bool ReportsMatch(ModerationReport? persisted, ModerationReport supplied) =>
        persisted is not null &&
        persisted.ReportId == supplied.ReportId &&
        persisted.ReporterModuleProfileId == supplied.ReporterModuleProfileId &&
        persisted.ReportedResourceId == supplied.ReportedResourceId &&
        string.Equals(persisted.ReportedResourceType, supplied.ReportedResourceType, StringComparison.Ordinal) &&
        string.Equals(persisted.ModuleScope, supplied.ModuleScope, StringComparison.Ordinal) &&
        persisted.SubmittedAtUtc == supplied.SubmittedAtUtc;

    private static bool IsValidScopeAndRevisions(
        Guid actorAccountId,
        Guid caseId,
        string moduleScope,
        long expectedCaseRevision,
        long expectedAssignmentRevision) =>
        actorAccountId != Guid.Empty &&
        caseId != Guid.Empty &&
        IsSupportedModule(moduleScope) &&
        expectedCaseRevision > 0 &&
        expectedAssignmentRevision > 0;

    private static bool IsSupportedModule(string moduleScope) =>
        moduleScope is "learning" or "hobbies" or "social";
}
