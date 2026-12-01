using System;
using System.Threading;
using System.Threading.Tasks;

namespace Andril.Common.Moderation;

/// <summary>
/// Authorized moderation case workflow actions requiring explicit M2 reviewer authority.
/// </summary>
public enum ModerationCaseAction
{
    InspectMetadata = 1,
    AssignReviewer = 2,
    InspectEvidence = 3,
    RecordDecision = 4
}

/// <summary>
/// Authoritative lifecycle states for a report-bound moderation case.
/// </summary>
public enum ModerationCaseLifecycleState
{
    Open = 1,
    Assigned = 2,
    Decided = 3,
    Closed = 4
}

/// <summary>
/// Canonical moderation outcome classifications recorded upon atomic decision commit.
/// </summary>
public enum ModerationCaseDecisionKind
{
    NoViolation = 1,
    ContentRemoved = 2,
    AccountRestricted = 3,
    Escalated = 4
}

/// <summary>
/// Deterministic result classification for moderation case coordination operations.
/// </summary>
public enum ModerationCaseOutcome
{
    Success = 0,
    Denied = 1,
    InvalidRequest = 2,
    ReportBindingMismatch = 3,
    ReviewerUnauthorized = 4,
    Conflict = 5,
    AuditUnavailable = 6
}

/// <summary>
/// M2 reviewer authority proof bound strictly to account, case, action, grant revision, and module scope.
/// Ordinary administrative permissions never satisfy this authorization contract.
/// </summary>
public sealed record ModerationCaseReviewerAuthorization(
    bool IsAuthorized,
    Guid ReviewerAccountId,
    Guid ReviewerGrantRevision,
    string ModuleScope,
    Guid CaseId)
{
    public static ModerationCaseReviewerAuthorization Denied(Guid reviewerAccountId, string moduleScope, Guid caseId) =>
        new(false, reviewerAccountId, Guid.Empty, moduleScope ?? string.Empty, caseId);

    public override string ToString() => "ModerationCaseReviewerAuthorization [private grant omitted]";
}

/// <summary>
/// Canonical persisted moderation case snapshot carrying independent case, assignment, and evidence revisions.
/// </summary>
public sealed record ModerationCaseRecord
{
    public ModerationCase Case { get; }
    public ModerationCaseLifecycleState State { get; }
    public long CaseRevision { get; }
    public long AssignmentRevision { get; }
    public long EvidenceRevision { get; }
    public Guid? AssignedReviewerAccountId { get; }
    public Guid? DecisionId { get; }
    public ModerationCaseDecisionKind? DecisionKind { get; }
    public Guid? DecisionActorAccountId { get; }
    public DateTimeOffset? DecidedAtUtc { get; }

    public ModerationCaseRecord(
        ModerationCase moderationCase,
        ModerationCaseLifecycleState state,
        long caseRevision,
        long assignmentRevision,
        long evidenceRevision,
        Guid? assignedReviewerAccountId = null,
        Guid? decisionId = null,
        ModerationCaseDecisionKind? decisionKind = null,
        Guid? decisionActorAccountId = null,
        DateTimeOffset? decidedAtUtc = null)
    {
        Case = moderationCase ?? throw new ArgumentNullException(nameof(moderationCase));
        if (!Enum.IsDefined(state))
        {
            throw new ArgumentOutOfRangeException(nameof(state), "Valid case lifecycle state is required.");
        }

        if (caseRevision <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(caseRevision), "Case revision must be positive.");
        }

        if (assignmentRevision <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(assignmentRevision), "Assignment revision must be positive.");
        }

        if (evidenceRevision <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(evidenceRevision), "Evidence revision must be positive.");
        }

        State = state;
        CaseRevision = caseRevision;
        AssignmentRevision = assignmentRevision;
        EvidenceRevision = evidenceRevision;
        AssignedReviewerAccountId = assignedReviewerAccountId;
        DecisionId = decisionId;
        DecisionKind = decisionKind;
        DecisionActorAccountId = decisionActorAccountId;
        DecidedAtUtc = decidedAtUtc?.ToUniversalTime();
    }

    public override string ToString() => $"ModerationCaseRecord ({State}) [private bindings omitted]";
}

/// <summary>
/// Minimized, digest-bound moderation evidence projection containing zero full chat histories,
/// Diary entries, or unrelated cross-module profile disclosures.
/// </summary>
public sealed record ModerationCaseMinimizedEvidence(
    Guid CaseId,
    Guid SourceReportId,
    string ModuleScope,
    long EvidenceRevision,
    string TargetKind,
    string MinimizedSummaryDigest,
    DateTimeOffset IssuedAtUtc)
{
    public override string ToString() => "ModerationCaseMinimizedEvidence [minimized payload omitted]";
}

/// <summary>
/// Minimal security audit record emitted prior to returning disclosed evidence or committed decisions.
/// </summary>
public sealed record ModerationCaseAuditEntry(
    Guid AuditId,
    Guid CaseId,
    string ModuleScope,
    Guid ActorAccountId,
    Guid ReviewerGrantRevision,
    ModerationCaseAction Action,
    long CaseRevision,
    long AssignmentRevision,
    long? EvidenceRevision,
    DateTimeOffset RecordedAtUtc)
{
    public override string ToString() => $"ModerationCaseAuditEntry ({Action}) [private details omitted]";
}

/// <summary>
/// Uniform non-disclosing outcome envelope for moderation case coordination operations.
/// </summary>
public sealed record ModerationCaseOperationResult<T>(
    ModerationCaseOutcome Outcome,
    T? Value = default)
{
    public bool Succeeded => Outcome == ModerationCaseOutcome.Success;

    public override string ToString() => $"ModerationCaseOperationResult ({Outcome})";
}

/// <summary>
/// M2 reviewer authority boundary for moderation case access, assignment, evidence inspection, and decisions.
/// Strictly separate from ordinary administrative permissions.
/// </summary>
public interface IModerationCaseReviewerAuthority
{
    Task<ModerationCaseReviewerAuthorization> AuthorizeReviewerAsync(
        Guid actorAccountId,
        ModerationCase moderationCase,
        ModerationCaseAction action,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Transactional canonical moderation case persistence boundary with optimistic revision conflict detection.
/// </summary>
public interface IModerationCaseRepository
{
    Task<ModerationCaseOperationResult<ModerationCaseRecord>> OpenBoundCaseAsync(
        ModerationReport sourceReport,
        ModerationCase moderationCase,
        CancellationToken cancellationToken = default);

    Task<ModerationCaseRecord?> GetCaseAsync(
        Guid caseId,
        string moduleScope,
        CancellationToken cancellationToken = default);

    Task<ModerationCaseOperationResult<ModerationCaseRecord>> TryAssignReviewerAsync(
        Guid caseId,
        string moduleScope,
        Guid reviewerAccountId,
        long expectedCaseRevision,
        long expectedAssignmentRevision,
        CancellationToken cancellationToken = default);

    Task<ModerationCaseOperationResult<ModerationCaseRecord>> TryRecordDecisionAsync(
        Guid caseId,
        string moduleScope,
        Guid decisionId,
        ModerationCaseDecisionKind decisionKind,
        Guid reviewerAccountId,
        long expectedCaseRevision,
        long expectedAssignmentRevision,
        long expectedEvidenceRevision,
        DateTimeOffset decidedAtUtc,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Protected minimized evidence reader bound to exact case, source report, module scope, and evidence revision.
/// </summary>
public interface IModerationCaseEvidenceReader
{
    Task<ModerationCaseMinimizedEvidence?> ReadMinimizedEvidenceAsync(
        ModerationCaseRecord moderationCase,
        long expectedEvidenceRevision,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Durable audit sink boundary required for evidence inspection and decision commits.
/// </summary>
public interface IModerationCaseAuditWriter
{
    Task<bool> RecordAuditAsync(
        ModerationCaseAuditEntry entry,
        CancellationToken cancellationToken = default);
}

public sealed class DenyAllModerationCaseReviewerAuthority : IModerationCaseReviewerAuthority
{
    public Task<ModerationCaseReviewerAuthorization> AuthorizeReviewerAsync(
        Guid actorAccountId,
        ModerationCase moderationCase,
        ModerationCaseAction action,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ModerationCaseReviewerAuthorization.Denied(
            actorAccountId,
            moderationCase?.ModuleScope ?? string.Empty,
            moderationCase?.CaseId ?? Guid.Empty));
    }
}

public sealed class DenyAllModerationCaseRepository : IModerationCaseRepository
{
    public Task<ModerationCaseOperationResult<ModerationCaseRecord>> OpenBoundCaseAsync(
        ModerationReport sourceReport,
        ModerationCase moderationCase,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Denied));
    }

    public Task<ModerationCaseRecord?> GetCaseAsync(
        Guid caseId,
        string moduleScope,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<ModerationCaseRecord?>(null);
    }

    public Task<ModerationCaseOperationResult<ModerationCaseRecord>> TryAssignReviewerAsync(
        Guid caseId,
        string moduleScope,
        Guid reviewerAccountId,
        long expectedCaseRevision,
        long expectedAssignmentRevision,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Denied));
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
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Denied));
    }
}

public sealed class DenyAllModerationCaseEvidenceReader : IModerationCaseEvidenceReader
{
    public Task<ModerationCaseMinimizedEvidence?> ReadMinimizedEvidenceAsync(
        ModerationCaseRecord moderationCase,
        long expectedEvidenceRevision,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<ModerationCaseMinimizedEvidence?>(null);
    }
}

public sealed class DenyAllModerationCaseAuditWriter : IModerationCaseAuditWriter
{
    public Task<bool> RecordAuditAsync(
        ModerationCaseAuditEntry entry,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(false);
    }
}
