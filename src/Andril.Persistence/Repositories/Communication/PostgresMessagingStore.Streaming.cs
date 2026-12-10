using Andril.Communication.Chat;
using Andril.Communication.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Communication;

public sealed record StoredLiveStream(
    Guid StreamId, ChatModule Module, Guid ConversationId, Guid HostProfileId,
    string RoomName, int ParticipantLimit, string State, long Version,
    DateTimeOffset ExpiresAtUtc, DateTimeOffset? StartedAtUtc, DateTimeOffset? EndedAtUtc);

public sealed partial class PostgresMessagingStore
{
    public async Task<bool> TryRecordLiveStreamWebhookEventAsync(
        string providerEventId, string roomName, string eventKind, string? participantIdentity,
        string fingerprint, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(providerEventId) || string.IsNullOrWhiteSpace(roomName) ||
            string.IsNullOrWhiteSpace(eventKind) || string.IsNullOrWhiteSpace(fingerprint))
            return false;

        await using var lease = await BeginGrantAsync(new("webhook", null, null, null,
            null, null, providerEventId.Trim(),
            $"{roomName.Trim()}\n{eventKind.Trim().ToLowerInvariant()}\n{fingerprint.Trim()}"), cancellationToken);
        if (lease is null) return false;
        var recorded = await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.record_live_stream_webhook_event(
                {providerEventId.Trim()}, {roomName.Trim()}, {eventKind.Trim().ToLowerInvariant()},
                {participantIdentity}, {fingerprint.Trim()}, {_clock.GetUtcNow().ToUniversalTime()}) AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return recorded;
    }

    public async Task<Guid?> CreateLiveStreamAsync(Guid subjectId, ChatModule module,
        Guid conversationId, Guid hostProfileId, Guid streamId, string roomName,
        Guid idempotencyKey, string fingerprint, int participantLimit,
        DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default)
    {
        var key = ToModuleKey(module);
        if (key is null || subjectId == Guid.Empty || conversationId == Guid.Empty ||
            hostProfileId == Guid.Empty || streamId == Guid.Empty || idempotencyKey == Guid.Empty ||
            string.IsNullOrWhiteSpace(roomName) || fingerprint.Length != 64 ||
            participantLimit < 2 || expiresAtUtc <= _clock.GetUtcNow())
            return null;
        await using var lease = await BeginGrantAsync(new("create_stream", subjectId, key,
            hostProfileId, conversationId, streamId, idempotencyKey.ToString("D"), fingerprint), cancellationToken);
        if (lease is null) return null;
        var now = _clock.GetUtcNow().ToUniversalTime();
        var created = await db.Database.SqlQuery<Guid?>($"""
            SELECT andril_chat.create_live_stream_session(
                {streamId}, {subjectId}, {key}, {conversationId}, {hostProfileId},
                {roomName}, {idempotencyKey}, {fingerprint}, {participantLimit}, {now}, {expiresAtUtc})
                AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return created;
    }

    public async Task<StoredLiveStream?> ReadLiveStreamAsync(Guid subjectId, ChatModule module,
        Guid conversationId, Guid profileId, Guid streamId, CancellationToken cancellationToken = default)
    {
        var key = ToModuleKey(module);
        if (key is null || subjectId == Guid.Empty || profileId == Guid.Empty || streamId == Guid.Empty)
            return null;
        await using var lease = await BeginGrantAsync(new("read_stream", subjectId, key,
            profileId, conversationId, streamId), cancellationToken);
        if (lease is null) return null;
        var row = await db.Database.SqlQuery<LiveStreamRow>($"""
            SELECT stream_id AS "StreamId", module AS "Module", conversation_id AS "ConversationId",
                   host_profile_id AS "HostProfileId", room_name AS "RoomName",
                   participant_limit AS "ParticipantLimit", state AS "State", version AS "Version",
                   expires_at_utc AS "ExpiresAtUtc", started_at_utc AS "StartedAtUtc", ended_at_utc AS "EndedAtUtc"
            FROM andril_chat.read_live_stream_session({subjectId}, {key}, {conversationId}, {profileId}, {streamId})
            """).SingleOrDefaultAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return row is null ? null : Map(row);
    }

    public async Task<string?> JoinLiveStreamAsync(Guid subjectId, ChatModule module,
        Guid conversationId, Guid profileId, Guid streamId, CancellationToken cancellationToken = default)
    {
        var key = ToModuleKey(module);
        if (key is null || subjectId == Guid.Empty || profileId == Guid.Empty || streamId == Guid.Empty)
            return null;
        await using var lease = await BeginGrantAsync(new("join_stream", subjectId, key,
            profileId, conversationId, streamId), cancellationToken);
        if (lease is null) return null;
        var role = await db.Database.SqlQuery<string?>($"""
            SELECT andril_chat.join_live_stream(
                {subjectId}, {key}, {conversationId}, {profileId}, {streamId}, {_clock.GetUtcNow().ToUniversalTime()})
                AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return role;
    }

    public async Task<bool> LeaveLiveStreamAsync(Guid subjectId, ChatModule module,
        Guid conversationId, Guid profileId, Guid streamId, CancellationToken cancellationToken = default)
    {
        var key = ToModuleKey(module);
        if (key is null || subjectId == Guid.Empty || profileId == Guid.Empty || streamId == Guid.Empty)
            return false;
        await using var lease = await BeginGrantAsync(new("leave_stream", subjectId, key,
            profileId, conversationId, streamId), cancellationToken);
        if (lease is null) return false;
        var left = await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.leave_live_stream(
                {subjectId}, {key}, {conversationId}, {profileId}, {streamId}, {_clock.GetUtcNow().ToUniversalTime()})
                AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return left;
    }

    public async Task<bool> TransitionLiveStreamAsync(Guid subjectId, ChatModule module,
        Guid conversationId, Guid hostProfileId, Guid streamId, long expectedVersion,
        string nextState, CancellationToken cancellationToken = default)
    {
        var key = ToModuleKey(module);
        var state = nextState?.Trim().ToLowerInvariant();
        if (key is null || subjectId == Guid.Empty || hostProfileId == Guid.Empty ||
            streamId == Guid.Empty || expectedVersion < 1 ||
            state is not ("live" or "ended" or "revoked" or "expired" or "failed"))
            return false;
        await using var lease = await BeginGrantAsync(new("transition_stream", subjectId, key,
            hostProfileId, conversationId, streamId, state), cancellationToken);
        if (lease is null) return false;
        var transitioned = await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.transition_live_stream(
                {subjectId}, {key}, {conversationId}, {hostProfileId}, {streamId},
                {expectedVersion}, {state}, {_clock.GetUtcNow().ToUniversalTime()}) AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return transitioned;
    }

    private static StoredLiveStream Map(LiveStreamRow r) => new(r.StreamId,
        r.Module switch { "learning" => ChatModule.Learning, "hobbies" => ChatModule.Hobbies, _ => ChatModule.Social },
        r.ConversationId, r.HostProfileId, r.RoomName, r.ParticipantLimit, r.State,
        r.Version, r.ExpiresAtUtc, r.StartedAtUtc, r.EndedAtUtc);

    private sealed record LiveStreamRow(Guid StreamId, string Module, Guid ConversationId,
        Guid HostProfileId, string RoomName, int ParticipantLimit, string State, long Version,
        DateTimeOffset ExpiresAtUtc, DateTimeOffset? StartedAtUtc, DateTimeOffset? EndedAtUtc);
}
