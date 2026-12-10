using Andril.Common.Moderation;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Moderation;

/// <summary>
/// Authoritative PostgreSQL persistence and M2 reviewer authorization store for
/// human-reviewed Moderation Cases (`B03-T29`). Strictly isolates reviewer grants
/// from ordinary admin permissions and persists optimistic revision checks + audit trail.
/// </summary>
public sealed class PostgresModerationCaseStore(
    SocialRuntimeDbContext db,
    TimeProvider? clock = null)
    : IModerationCaseRepository,
      IModerationCaseEvidenceReader,
      IModerationCaseAuditWriter,
      IModerationCaseReviewerAuthority
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ModerationCaseReviewerAuthorization> AuthorizeReviewerAsync(
        Guid actorAccountId,
        ModerationCase moderationCase,
        ModerationCaseAction action,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (actorAccountId == Guid.Empty ||
            moderationCase is null ||
            moderationCase.CaseId == Guid.Empty ||
            !Enum.IsDefined(action))
        {
            return ModerationCaseReviewerAuthorization.Denied(
                actorAccountId,
                moderationCase?.ModuleScope ?? string.Empty,
                moderationCase?.CaseId ?? Guid.Empty);
        }

        var grant = await db.Database.SqlQuery<GrantRow>($"""
            SELECT is_authorized AS "IsAuthorized",
                grant_revision AS "GrantRevision"
            FROM andril_moderation.authorize_reviewer(
                {actorAccountId},
                {moderationCase.ModuleScope},
                {moderationCase.CaseId},
                {(int)action})
            """).SingleOrDefaultAsync(cancellationToken);

        return grant is { IsAuthorized: true } && grant.GrantRevision != Guid.Empty
            ? new ModerationCaseReviewerAuthorization(
                true,
                actorAccountId,
                grant.GrantRevision,
                moderationCase.ModuleScope,
                moderationCase.CaseId)
            : ModerationCaseReviewerAuthorization.Denied(
                actorAccountId,
                moderationCase.ModuleScope,
                moderationCase.CaseId);
    }

    public async Task<IReadOnlyList<ModerationCaseRecord>?> ListAuthorizedCasesAsync(
        Guid accountId, string moduleScope, int limit, CancellationToken cancellationToken)
    {
        if (accountId == Guid.Empty || moduleScope is not ("learning" or "hobbies" or "social") ||
            limit is < 1 or > 50)
            return null;

        // The definer function returns no rows without a grant and a single null-case
        // row for an authorized empty queue. It never projects private evidence.
        var rows = await db.Database.SqlQuery<QueueRow>($"""
            SELECT grant_revision AS "GrantRevision",
                case_id AS "CaseId",
                source_report_id AS "SourceReportId",
                module_scope AS "ModuleScope",
                opened_at_utc AS "OpenedAtUtc",
                state AS "State",
                case_revision AS "CaseRevision",
                assignment_revision AS "AssignmentRevision",
                evidence_revision AS "EvidenceRevision",
                assigned_reviewer_account_id AS "AssignedReviewerAccountId",
                decision_id AS "DecisionId",
                decision_kind AS "DecisionKind",
                decision_actor_account_id AS "DecisionActorAccountId",
                decided_at_utc AS "DecidedAtUtc"
            FROM andril_moderation.read_reviewer_case_queue(
                {accountId}, {moduleScope}, {limit})
            """).ToListAsync(cancellationToken);

        if (rows.Count is 0 or > 50 || rows[0].GrantRevision == Guid.Empty)
            return null;

        var grantRevision = rows[0].GrantRevision;
        var records = new List<ModerationCaseRecord>(rows.Count);
        foreach (var row in rows)
        {
            if (row.GrantRevision != grantRevision || row.ModuleScope != moduleScope)
                return null;
            if (row.CaseId is not { } caseId)
            {
                if (rows.Count != 1)
                    return null;
                break;
            }
            if (row.SourceReportId is not { } reportId ||
                row.OpenedAtUtc is not { } openedAt ||
                row.State is not { } state ||
                row.CaseRevision is not { } caseRevision ||
                row.AssignmentRevision is not { } assignmentRevision ||
                row.EvidenceRevision is not { } evidenceRevision)
                return null;

            records.Add(new ModerationCaseRecord(
                new ModerationCase(caseId, reportId, moduleScope, openedAt),
                (ModerationCaseLifecycleState)state, caseRevision,
                assignmentRevision, evidenceRevision,
                row.AssignedReviewerAccountId, row.DecisionId,
                row.DecisionKind is { } decisionKind
                    ? (ModerationCaseDecisionKind?)decisionKind : null,
                row.DecisionActorAccountId, row.DecidedAtUtc));
        }

        // A changed or revoked grant between enumeration and this final read fails closed.
        var current = await db.Database.SqlQuery<bool>($"""
            SELECT andril_moderation.reviewer_queue_grant_current(
                {accountId}, {moduleScope}, {grantRevision}) AS "Value"
            """).SingleAsync(cancellationToken);
        return current ? records : null;
    }
    public async Task<ModerationCaseOperationResult<ModerationCaseRecord>> OpenBoundCaseAsync(
        ModerationReport sourceReport,
        ModerationCase moderationCase,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sourceReport is null ||
            moderationCase is null ||
            moderationCase.SourceReportId != sourceReport.ReportId ||
            !string.Equals(moderationCase.ModuleScope, sourceReport.ModuleScope, StringComparison.Ordinal))
        {
            return new(ModerationCaseOutcome.ReportBindingMismatch);
        }

        var digest = $"report:{sourceReport.ReportId:D}|type:{sourceReport.ReportedResourceType}|module:{sourceReport.ModuleScope}";
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO andril_moderation.cases(
                case_id, source_report_id, module, target_resource_id, target_resource_type,
                minimized_summary_digest, state, case_revision, assignment_revision, evidence_revision, created_at_utc)
            VALUES (
                {moderationCase.CaseId}, {sourceReport.ReportId}, {moderationCase.ModuleScope},
                {sourceReport.ReportedResourceId}, {sourceReport.ReportedResourceType},
                {digest}, {(int)ModerationCaseLifecycleState.Open}, 1, 1, 1, {moderationCase.OpenedAtUtc})
            ON CONFLICT DO NOTHING
            """, cancellationToken);

        var current = await GetCaseAsync(moderationCase.CaseId, moderationCase.ModuleScope, cancellationToken);
        if (inserted == 0)
            return new(ModerationCaseOutcome.Conflict, current);

        return current is null
            ? new(ModerationCaseOutcome.Conflict)
            : new(ModerationCaseOutcome.Success, current);
    }

    public async Task<ModerationCaseRecord?> GetCaseAsync(
        Guid caseId,
        string moduleScope,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (caseId == Guid.Empty || string.IsNullOrWhiteSpace(moduleScope))
            return null;

        var row = await db.Database.SqlQuery<CaseRow>($"""
            SELECT case_id AS "CaseId",
                source_report_id AS "SourceReportId",
                module AS "ModuleScope",
                created_at_utc AS "OpenedAtUtc",
                state AS "State",
                case_revision AS "CaseRevision",
                assignment_revision AS "AssignmentRevision",
                evidence_revision AS "EvidenceRevision",
                assigned_reviewer_account_id AS "AssignedReviewerAccountId",
                decision_id AS "DecisionId",
                decision_kind AS "DecisionKind",
                decision_actor_account_id AS "DecisionActorAccountId",
                decided_at_utc AS "DecidedAtUtc"
            FROM andril_moderation.cases
            WHERE case_id = {caseId} AND module = {moduleScope}
            """).SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : new ModerationCaseRecord(
                new ModerationCase(row.CaseId, row.SourceReportId, row.ModuleScope, row.OpenedAtUtc),
                (ModerationCaseLifecycleState)row.State,
                row.CaseRevision,
                row.AssignmentRevision,
                row.EvidenceRevision,
                row.AssignedReviewerAccountId,
                row.DecisionId,
                row.DecisionKind is { } dk ? (ModerationCaseDecisionKind?)dk : null,
                row.DecisionActorAccountId,
                row.DecidedAtUtc);
    }

    public async Task<ModerationCaseOperationResult<ModerationCaseRecord>> TryAssignReviewerAsync(
        Guid caseId,
        string moduleScope,
        Guid reviewerAccountId,
        long expectedCaseRevision,
        long expectedAssignmentRevision,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (caseId == Guid.Empty || reviewerAccountId == Guid.Empty || expectedCaseRevision <= 0 || expectedAssignmentRevision <= 0)
            return new(ModerationCaseOutcome.InvalidRequest);

        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_moderation.cases
            SET state = {(int)ModerationCaseLifecycleState.Assigned},
                assigned_reviewer_account_id = {reviewerAccountId},
                case_revision = case_revision + 1,
                assignment_revision = assignment_revision + 1
            WHERE case_id = {caseId}
                AND module = {moduleScope}
                AND state IN ({(int)ModerationCaseLifecycleState.Open}, {(int)ModerationCaseLifecycleState.Assigned})
                AND case_revision = {expectedCaseRevision}
                AND assignment_revision = {expectedAssignmentRevision}
            """, cancellationToken);

        var current = await GetCaseAsync(caseId, moduleScope, cancellationToken);
        return updated == 1 && current is not null
            ? new(ModerationCaseOutcome.Success, current)
            : new(ModerationCaseOutcome.Conflict, current);
    }

    public async Task<ModerationCaseOperationResult<ModerationCaseRecord>> TryRecordDecisionAsync(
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
        if (caseId == Guid.Empty || decisionId == Guid.Empty || reviewerAccountId == Guid.Empty || !Enum.IsDefined(decisionKind))
            return new(ModerationCaseOutcome.InvalidRequest);

        var utc = decidedAtUtc.ToUniversalTime();
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_moderation.cases
            SET state = {(int)ModerationCaseLifecycleState.Decided},
                decision_id = {decisionId},
                decision_kind = {(int)decisionKind},
                decision_actor_account_id = {reviewerAccountId},
                decided_at_utc = {utc},
                case_revision = case_revision + 1
            WHERE case_id = {caseId}
                AND module = {moduleScope}
                AND state = {(int)ModerationCaseLifecycleState.Assigned}
                AND assigned_reviewer_account_id = {reviewerAccountId}
                AND case_revision = {expectedCaseRevision}
                AND assignment_revision = {expectedAssignmentRevision}
                AND evidence_revision = {expectedEvidenceRevision}
            """, cancellationToken);

        var current = await GetCaseAsync(caseId, moduleScope, cancellationToken);
        return updated == 1 && current is not null
            ? new(ModerationCaseOutcome.Success, current)
            : new(ModerationCaseOutcome.Conflict, current);
    }

    public async Task<ModerationCaseMinimizedEvidence?> ReadMinimizedEvidenceAsync(
        ModerationCaseRecord moderationCase,
        long expectedEvidenceRevision,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (moderationCase is null || expectedEvidenceRevision <= 0)
            return null;

        var row = await db.Database.SqlQuery<EvidenceRow>($"""
            SELECT case_id AS "CaseId",
                source_report_id AS "SourceReportId",
                module AS "ModuleScope",
                evidence_revision AS "EvidenceRevision",
                target_resource_type AS "TargetKind",
                minimized_summary_digest AS "MinimizedSummaryDigest"
            FROM andril_moderation.cases
            WHERE case_id = {moderationCase.Case.CaseId}
                AND module = {moderationCase.Case.ModuleScope}
                AND evidence_revision = {expectedEvidenceRevision}
            """).SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : new ModerationCaseMinimizedEvidence(
                row.CaseId,
                row.SourceReportId,
                row.ModuleScope,
                row.EvidenceRevision,
                row.TargetKind,
                row.MinimizedSummaryDigest,
                _clock.GetUtcNow());
    }

    public async Task<bool> RecordAuditAsync(
        ModerationCaseAuditEntry entry,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (entry is null || entry.AuditId == Guid.Empty || entry.CaseId == Guid.Empty)
            return false;

        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO andril_moderation.case_audit_events(
                audit_id, case_id, module, actor_account_id, reviewer_grant_revision,
                action, case_revision, assignment_revision, evidence_revision, recorded_at_utc)
            VALUES (
                {entry.AuditId}, {entry.CaseId}, {entry.ModuleScope}, {entry.ActorAccountId},
                {entry.ReviewerGrantRevision}, {(int)entry.Action}, {entry.CaseRevision},
                {entry.AssignmentRevision}, {entry.EvidenceRevision}, {entry.RecordedAtUtc})
            ON CONFLICT DO NOTHING
            """, cancellationToken);

        return inserted == 1;
    }

    private sealed record QueueRow(
        Guid GrantRevision,
        Guid? CaseId,
        Guid? SourceReportId,
        string ModuleScope,
        DateTimeOffset? OpenedAtUtc,
        int? State,
        long? CaseRevision,
        long? AssignmentRevision,
        long? EvidenceRevision,
        Guid? AssignedReviewerAccountId,
        Guid? DecisionId,
        int? DecisionKind,
        Guid? DecisionActorAccountId,
        DateTimeOffset? DecidedAtUtc);

    private sealed record GrantRow(bool IsAuthorized, Guid GrantRevision);

    private sealed record CaseRow(
        Guid CaseId,
        Guid SourceReportId,
        string ModuleScope,
        DateTimeOffset OpenedAtUtc,
        int State,
        long CaseRevision,
        long AssignmentRevision,
        long EvidenceRevision,
        Guid? AssignedReviewerAccountId,
        Guid? DecisionId,
        int? DecisionKind,
        Guid? DecisionActorAccountId,
        DateTimeOffset? DecidedAtUtc);

    private sealed record EvidenceRow(
        Guid CaseId,
        Guid SourceReportId,
        string ModuleScope,
        long EvidenceRevision,
        string TargetKind,
        string MinimizedSummaryDigest);
}
