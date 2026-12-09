using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Moderation;

/// <summary>
/// Persisted PostgreSQL implementation of `IAiSafetyReviewGateway` (`B04-T10`).
/// Leaves heuristic classification fail-closed unless an approved classifier is supplied,
/// enforces stable request/trigger idempotency in `andril_moderation`, and binds major human-review
/// decisions strictly to M2 reviewer authority (`authorize_reviewer`).
/// Never discloses raw diary/person-to-person conversation text in diagnostics.
/// </summary>
public interface IAdminAiSafetyReviewStore
{
    Task<IReadOnlyList<PostgresAiSafetyReviewGateway.AiSafetyPendingFlagSummary>> ListPendingFlagsAsync(
        Guid reviewerAccountId,
        string moduleScope,
        int limit,
        CancellationToken cancellationToken = default);

    Task<PostgresAiSafetyReviewGateway.AiSafetyFlagDetailResult> GetFlagAsync(
        Guid reviewerAccountId,
        Guid flagId,
        string moduleScope,
        CancellationToken cancellationToken = default);

    Task<PostgresAiSafetyReviewGateway.AiSafetyHumanDecisionResult> RecordHumanDecisionAsync(
        Guid flagId,
        Guid reviewerAccountId,
        string moduleScope,
        Guid decisionId,
        string decisionStatus,
        long? expectedRevision = null,
        CancellationToken cancellationToken = default);
}

public sealed class PostgresAiSafetyReviewGateway(
    SocialRuntimeDbContext db,
    TimeProvider? clock = null) : IAiSafetyReviewGateway, IAdminAiSafetyReviewStore
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public Task<AiSafetyAssessmentResult> AssessAsync(
        AiSafetyAssessmentRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        // Fail closed when no live moderation classifier policy is configured; never invent thresholds.
        return Task.FromResult(new AiSafetyAssessmentResult(
            request.Subject,
            request.ContentDigest,
            Guid.NewGuid(),
            AiSafetyOutcome.PolicyUnavailable));
    }

    public async Task<AiReviewAcknowledgement> SubmitUserReportAsync(
        AiReviewRequestBinding request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var moduleKey = ToModuleKey(request.Actor.Module);
        if (moduleKey is null || request.Origin != AiReviewOrigin.UserReport)
            return new AiReviewAcknowledgement(request, AiReviewAcknowledgementOutcome.Denied);

        var candidateReceiptId = Guid.NewGuid();
        var now = _clock.GetUtcNow();
        var row = await db.Database.SqlQuery<ReceiptRow>($"""
            SELECT outcome AS "Outcome",
                   receipt_id AS "ReceiptId"
              FROM andril_moderation.submit_ai_user_report(
                {candidateReceiptId},
                {request.RequestId},
                {request.Actor.UserId},
                {request.ConversationId},
                {request.MessageId},
                {moduleKey},
                {now})
            """).SingleOrDefaultAsync(cancellationToken);

        return row is { Outcome: "Accepted", ReceiptId: { } rid }
            ? new AiReviewAcknowledgement(request, AiReviewAcknowledgementOutcome.Accepted, rid)
            : new AiReviewAcknowledgement(request, AiReviewAcknowledgementOutcome.Denied);
    }

    public async Task<AiValidatedSafetyFlag?> ValidateFlagAsync(
        AiSafetySubject subject,
        Guid flagId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        cancellationToken.ThrowIfCancellationRequested();

        var moduleKey = ToModuleKey(subject.Attempt.Operation.Actor.Module);
        if (flagId == Guid.Empty || moduleKey is null)
            return null;

        var row = await db.Database.SqlQuery<FlagRow>($"""
            SELECT flag_id AS "FlagId",
                   evidence_revision AS "EvidenceRevision",
                   validated AS "Validated",
                   serious_routing_policy_verified AS "SeriousRoutingPolicyVerified",
                   purpose_approved AS "PurposeApproved",
                   evidence_handling_permission_verified AS "EvidenceHandlingPermissionVerified",
                   lifecycle_permits AS "LifecyclePermits"
              FROM andril_moderation.validate_ai_safety_flag(
                {flagId},
                {subject.Attempt.Operation.Actor.UserId},
                {subject.Attempt.Operation.ConversationId},
                {subject.MessageId},
                {moduleKey})
            """).SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : new AiValidatedSafetyFlag(
                subject,
                row.FlagId,
                row.EvidenceRevision,
                row.Validated,
                row.SeriousRoutingPolicyVerified,
                row.PurposeApproved,
                row.EvidenceHandlingPermissionVerified,
                row.LifecyclePermits);
    }

    public async Task<AiReviewAcknowledgement> RouteValidatedFlagAsync(
        AiReviewRequestBinding request,
        AiValidatedSafetyFlag evidence,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(evidence);
        cancellationToken.ThrowIfCancellationRequested();

        var moduleKey = ToModuleKey(request.Actor.Module);
        if (moduleKey is null ||
            request.Origin != AiReviewOrigin.ValidatedFlag ||
            !evidence.Validated ||
            !evidence.SeriousRoutingPolicyVerified ||
            !evidence.PurposeApproved ||
            !evidence.EvidenceHandlingPermissionVerified ||
            !evidence.LifecyclePermits)
        {
            return new AiReviewAcknowledgement(request, AiReviewAcknowledgementOutcome.PolicyUnavailable);
        }

        var candidateReceiptId = Guid.NewGuid();
        var now = _clock.GetUtcNow();
        var row = await db.Database.SqlQuery<ReceiptRow>($"""
            SELECT outcome AS "Outcome",
                   receipt_id AS "ReceiptId"
              FROM andril_moderation.route_ai_safety_flag(
                {candidateReceiptId},
                {request.RequestId},
                {evidence.FlagId},
                {request.Actor.UserId},
                {request.ConversationId},
                {request.MessageId},
                {moduleKey},
                {now})
            """).SingleOrDefaultAsync(cancellationToken);

        return row?.Outcome switch
        {
            "Queued" when row.ReceiptId is { } rid =>
                new AiReviewAcknowledgement(request, AiReviewAcknowledgementOutcome.Queued, rid),
            "PolicyUnavailable" =>
                new AiReviewAcknowledgement(request, AiReviewAcknowledgementOutcome.PolicyUnavailable),
            _ => new AiReviewAcknowledgement(request, AiReviewAcknowledgementOutcome.Denied)
        };
    }

    public async Task<AiSafetyHumanDecisionResult> RecordHumanDecisionAsync(
        Guid flagId,
        Guid reviewerAccountId,
        string moduleScope,
        Guid decisionId,
        string decisionStatus,
        long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _clock.GetUtcNow();
        if (expectedRevision is null)
        {
            var legacyRow = await db.Database.SqlQuery<LegacyDecisionRow>($"""
                SELECT outcome AS "Outcome",
                       flag_id AS "FlagId",
                       decision_status AS "DecisionStatus"
                  FROM andril_moderation.decide_ai_safety_flag(
                    {flagId},
                    {reviewerAccountId},
                    {moduleScope},
                    {decisionId},
                    {decisionStatus},
                    {now})
                """).SingleOrDefaultAsync(cancellationToken);

            return legacyRow is null
                ? new AiSafetyHumanDecisionResult("Denied", flagId, null)
                : new AiSafetyHumanDecisionResult(legacyRow.Outcome, legacyRow.FlagId, legacyRow.DecisionStatus, DecisionId: decisionId);
        }

        var row = await db.Database.SqlQuery<DecisionRow>($"""
            SELECT outcome AS "Outcome",
                   flag_id AS "FlagId",
                   decision_status AS "DecisionStatus",
                   revision AS "Revision",
                   decided_at_utc AS "DecidedAtUtc"
              FROM andril_moderation.decide_ai_safety_flag_v2(
                {flagId},
                {reviewerAccountId},
                {moduleScope},
                {decisionId},
                {decisionStatus},
                {expectedRevision},
                {now})
            """).SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? new AiSafetyHumanDecisionResult("Denied", flagId, null)
            : new AiSafetyHumanDecisionResult(row.Outcome, row.FlagId, row.DecisionStatus, row.Revision, row.DecidedAtUtc, decisionId);
    }

    private static string? ToModuleKey(AiModule module) => module switch
    {
        AiModule.Learning => "learning",
        AiModule.Hobbies => "hobbies",
        AiModule.Social => "social",
        _ => null
    };

    private sealed record ReceiptRow(string Outcome, Guid? ReceiptId);

    private sealed record FlagRow(
        Guid FlagId,
        Guid EvidenceRevision,
        bool Validated,
        bool SeriousRoutingPolicyVerified,
        bool PurposeApproved,
        bool EvidenceHandlingPermissionVerified,
        bool LifecyclePermits);

    public async Task<IReadOnlyList<AiSafetyPendingFlagSummary>> ListPendingFlagsAsync(
        Guid reviewerAccountId,
        string moduleScope,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reviewerAccountId == Guid.Empty || moduleScope is not ("learning" or "hobbies" or "social"))
            return [];

        var authorized = await db.Database.SqlQuery<bool>($"""
            SELECT COALESCE((
                SELECT ar.is_authorized
                FROM andril_moderation.authorize_reviewer({reviewerAccountId}, {moduleScope}, {Guid.Empty}, 1) ar
                LIMIT 1
            ), false) AS "Value"
            """).SingleAsync(cancellationToken);

        if (!authorized)
            return [];

        var bound = Math.Clamp(limit, 1, 50);
        return await db.Database.SqlQuery<AiSafetyPendingFlagSummary>($"""
            SELECT f.flag_id AS "FlagId",
                   f.module AS "ModuleScope",
                   f.stage AS "Stage",
                   f.content_digest AS "ContentDigest",
                   f.evidence_revision AS "EvidenceRevision",
                   f.revision AS "Revision",
                   f.decision_status AS "DecisionStatus",
                   f.created_at_utc AS "CreatedAtUtc"
              FROM andril_moderation.ai_safety_flags f
             WHERE f.module = {moduleScope}
               AND f.decision_status = 'PendingHumanReview'
             ORDER BY f.created_at_utc ASC, f.flag_id ASC
             LIMIT {bound}
            """).ToListAsync(cancellationToken);
    }

    public async Task<AiSafetyFlagDetailResult> GetFlagAsync(
        Guid reviewerAccountId,
        Guid flagId,
        string moduleScope,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reviewerAccountId == Guid.Empty || flagId == Guid.Empty || moduleScope is not ("learning" or "hobbies" or "social"))
            return new AiSafetyFlagDetailResult("InvalidRequest", null);

        var authorized = await db.Database.SqlQuery<bool>($"""
            SELECT COALESCE((
                SELECT ar.is_authorized
                FROM andril_moderation.authorize_reviewer({reviewerAccountId}, {moduleScope}, {flagId}, 1) ar
                LIMIT 1
            ), false) AS "Value"
            """).SingleAsync(cancellationToken);

        if (!authorized)
            return new AiSafetyFlagDetailResult("ReviewerUnauthorized", null);

        var detail = await db.Database.SqlQuery<AiSafetyFlagDetail>($"""
            SELECT f.flag_id AS "FlagId",
                   f.module AS "ModuleScope",
                   f.stage AS "Stage",
                   f.content_digest AS "ContentDigest",
                   f.evidence_revision AS "EvidenceRevision",
                   f.revision AS "Revision",
                   f.decision_status AS "DecisionStatus",
                   f.decision_id AS "DecisionId",
                   f.decided_at_utc AS "DecidedAtUtc",
                   f.created_at_utc AS "CreatedAtUtc"
              FROM andril_moderation.ai_safety_flags f
             WHERE f.flag_id = {flagId}
               AND f.module = {moduleScope}
            """).SingleOrDefaultAsync(cancellationToken);

        return detail is null
            ? new AiSafetyFlagDetailResult("NotFound", null)
            : new AiSafetyFlagDetailResult("Found", detail);
    }

    public sealed record AiSafetyPendingFlagSummary(
        Guid FlagId,
        string ModuleScope,
        int Stage,
        string ContentDigest,
        Guid EvidenceRevision,
        long Revision,
        string DecisionStatus,
        DateTimeOffset CreatedAtUtc);

    public sealed record AiSafetyFlagDetail(
        Guid FlagId,
        string ModuleScope,
        int Stage,
        string ContentDigest,
        Guid EvidenceRevision,
        long Revision,
        string DecisionStatus,
        Guid? DecisionId,
        DateTimeOffset? DecidedAtUtc,
        DateTimeOffset CreatedAtUtc);

    public sealed record AiSafetyFlagDetailResult(string Outcome, AiSafetyFlagDetail? Flag);

    public sealed record AiSafetyHumanDecisionResult(
        string Outcome,
        Guid FlagId,
        string? DecisionStatus,
        long? Revision = null,
        DateTimeOffset? DecidedAtUtc = null,
        Guid? DecisionId = null);

    private sealed record LegacyDecisionRow(string Outcome, Guid FlagId, string? DecisionStatus);

    private sealed record DecisionRow(
        string Outcome,
        Guid FlagId,
        string? DecisionStatus,
        long? Revision,
        DateTimeOffset? DecidedAtUtc);
}
