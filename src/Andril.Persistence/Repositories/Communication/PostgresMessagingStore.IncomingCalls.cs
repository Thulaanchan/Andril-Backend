using Andril.Communication.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Communication;

public sealed record IncomingCallPosition(DateTimeOffset CreatedAtUtc, Guid CallId);
public sealed record IncomingCallItem(Guid CallId, Guid ConversationId, string Module,
    string CallType, string Status, long Version, DateTimeOffset UpdatedAtUtc);
public sealed record IncomingCallPage(IReadOnlyList<IncomingCallItem> Items, IncomingCallPosition? NextPosition);

public sealed partial class PostgresMessagingStore
{
    /// <summary>
    /// Scans at most limit candidates, then obtains a fresh conversation-bound grant
    /// for each delivery. A page may be empty with a continuation after revocation.
    /// No owner-login or missing-issuer fallback is permitted for discovery.
    /// </summary>
    public async Task<IncomingCallPage> DiscoverIncomingCallsAsync(Guid subjectId, ChatModule module,
        Guid actorProfileId, IncomingCallPosition? after = null, int limit = 25,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moduleKey = ToModuleKey(module);
        if (grantIssuer is null || moduleKey is null || subjectId == Guid.Empty
            || actorProfileId == Guid.Empty || limit is < 1 or > 100
            || (after is not null && (after.CallId == Guid.Empty || after.CreatedAtUtc == default)))
            return new([], null);

        List<IncomingCallCandidate> candidates;
        await using (var lease = await BeginGrantAsync(new("list", subjectId, moduleKey,
            actorProfileId, null), cancellationToken))
        {
            if (lease is null) return new([], null);
            var afterTime = after?.CreatedAtUtc.ToUniversalTime();
            var afterId = after?.CallId;
            candidates = await db.Database.SqlQuery<IncomingCallCandidate>($"""
                SELECT call_id AS "CallId", conversation_id AS "ConversationId",
                       caller_profile_id AS "CallerProfileId", created_at_utc AS "CreatedAtUtc"
                FROM andril_chat.list_incoming_call_candidates(
                    {subjectId}, {moduleKey}, {actorProfileId}, {afterTime}, {afterId}, {limit})
                """).ToListAsync(cancellationToken);
            await lease.CommitAsync(cancellationToken);
        }

        var items = new List<IncomingCallItem>();
        foreach (var candidate in candidates)
        {
            // The issuer resolves the current provider session/profile/relationship
            // again. Candidate IDs are selectors and cannot authorize this read.
            await using var lease = await BeginGrantAsync(new("read_call", subjectId, moduleKey,
                actorProfileId, candidate.ConversationId, candidate.CallId, "incoming",
                candidate.CallerProfileId.ToString("D")), cancellationToken);
            if (lease is null) continue;
            var row = await db.Database.SqlQuery<IncomingCallRow>($"""
                SELECT call_id AS "CallId", conversation_id AS "ConversationId",
                       call_type AS "CallType", status AS "Status", version AS "Version",
                       updated_at_utc AS "UpdatedAtUtc"
                FROM andril_chat.read_incoming_call(
                    {subjectId}, {moduleKey}, {actorProfileId}, {candidate.CallId})
                """).SingleOrDefaultAsync(cancellationToken);
            await lease.CommitAsync(cancellationToken);
            if (row is not null)
                items.Add(new(row.CallId, row.ConversationId, moduleKey, row.CallType,
                    row.Status, row.Version, row.UpdatedAtUtc));
        }

        return new(items, candidates.Count == limit
            ? new(candidates[^1].CreatedAtUtc, candidates[^1].CallId) : null);
    }

    private sealed record IncomingCallCandidate(Guid CallId, Guid ConversationId,
        Guid CallerProfileId, DateTimeOffset CreatedAtUtc);
    private sealed record IncomingCallRow(Guid CallId, Guid ConversationId, string CallType,
        string Status, long Version, DateTimeOffset UpdatedAtUtc);
}
