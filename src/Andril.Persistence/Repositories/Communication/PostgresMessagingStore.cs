using Andril.Communication.Chat;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Communication;

public sealed record StoredChatConversationSummary(
    Guid ConversationId,
    string Kind,
    Guid? GroupId,
    DateTimeOffset? LastMessageAtUtc,
    long UnreadCount);

public sealed record StoredMessagingMessage(
    Guid MessageId,
    Guid ConversationId,
    ChatModule Module,
    Guid SenderProfileId,
    string Text,
    DateTimeOffset CreatedAtUtc);

public sealed record StoredMessageReceipt(
    Guid ReaderProfileId,
    DateTimeOffset DeliveredAtUtc,
    DateTimeOffset? ReadAtUtc);

public sealed record StoredCallSession(
    Guid CallId,
    ChatModule Module,
    Guid ConversationId,
    string CallType,
    string RoomName,
    Guid CallerProfileId,
    Guid CalleeProfileId,
    string Status,
    long Version,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Runtime PostgreSQL repository over `andril_chat` (`MessagingStoreDbContext`) for
/// `B03-T26`, `B03-T27`, `B05-T11`, `B05-T12`, and `B05-T14`. Enforces verified subject ownership,
/// participant isolation, MoodTone fail-closed policy (including DB constraint), group chat sync,
/// delivery/read receipts, cursor pagination, and durable call session / webhook replay state.
/// </summary>
public sealed class PostgresMessagingStore(
    MessagingStoreDbContext db,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<IReadOnlyList<StoredChatConversationSummary>> ListConversationsAsync(
        Guid subjectId,
        ChatModule module,
        Guid actorProfileId,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moduleKey = ToModuleKey(module);
        if (moduleKey is null || subjectId == Guid.Empty || actorProfileId == Guid.Empty || limit is < 1 or > 100)
            return [];

        var rows = await db.Database.SqlQuery<ConversationSummaryRow>($"""
            SELECT conversation_id AS "ConversationId",
                   conversation_kind AS "Kind",
                   group_id AS "GroupId",
                   last_message_at_utc AS "LastMessageAtUtc",
                   unread_count AS "UnreadCount"
            FROM andril_chat.list_conversations({subjectId}, {moduleKey}, {actorProfileId}, {limit})
            """).ToListAsync(cancellationToken);

        return rows
            .Select(r => new StoredChatConversationSummary(r.ConversationId, r.Kind, r.GroupId, r.LastMessageAtUtc, r.UnreadCount))
            .ToArray();
    }

    public async Task<bool> CreateOrGetConversationAsync(
        Guid subjectId,
        ChatModule module,
        Guid conversationId,
        Guid actorProfileId,
        Guid peerProfileId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moduleKey = ToModuleKey(module);
        if (moduleKey is null ||
            subjectId == Guid.Empty ||
            conversationId == Guid.Empty ||
            actorProfileId == Guid.Empty ||
            peerProfileId == Guid.Empty ||
            actorProfileId == peerProfileId)
        {
            return false;
        }

        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.create_or_get_conversation(
                {subjectId},
                {moduleKey},
                {conversationId},
                {actorProfileId},
                {peerProfileId}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public async Task<Guid?> CreateOrSyncGroupConversationAsync(
        Guid subjectId,
        ChatModule module,
        Guid conversationId,
        Guid groupId,
        Guid actorProfileId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moduleKey = ToModuleKey(module);
        if (moduleKey is null ||
            subjectId == Guid.Empty ||
            conversationId == Guid.Empty ||
            groupId == Guid.Empty ||
            actorProfileId == Guid.Empty)
        {
            return null;
        }

        return await db.Database.SqlQuery<Guid?>($"""
            SELECT andril_chat.create_or_sync_group_conversation(
                {subjectId},
                {moduleKey},
                {conversationId},
                {groupId},
                {actorProfileId}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public async Task<StoredMessagingMessage?> AppendMessageAsync(
        Guid subjectId,
        ChatModule module,
        Guid conversationId,
        Guid senderProfileId,
        Guid messageId,
        string text,
        string? moodTone = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ChatTextMessageDraft.Create(module, conversationId, text, moodTone);

        var moduleKey = ToModuleKey(module)
            ?? throw new ArgumentOutOfRangeException(nameof(module), "Unsupported Chat module.");
        if (subjectId == Guid.Empty || messageId == Guid.Empty || senderProfileId == Guid.Empty)
            return null;

        var createdAtUtc = _clock.GetUtcNow();
        var persisted = await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.append_message(
                {subjectId},
                {messageId},
                {moduleKey},
                {conversationId},
                {senderProfileId},
                {text},
                {moodTone},
                {createdAtUtc}) AS "Value"
            """).SingleAsync(cancellationToken);

        if (!persisted)
            return null;

        var canonical = await db.Database.SqlQuery<MessageRow>($"""
            SELECT message_id AS "MessageId",
                sender_module_profile_id AS "SenderProfileId",
                text AS "Text",
                created_at_utc AS "CreatedAtUtc"
            FROM andril_chat.read_message(
                {subjectId},
                {moduleKey},
                {conversationId},
                {senderProfileId},
                {messageId})
            """).SingleOrDefaultAsync(cancellationToken);

        return canonical is null
            ? null
            : new StoredMessagingMessage(
                canonical.MessageId,
                conversationId,
                module,
                canonical.SenderProfileId,
                canonical.Text,
                canonical.CreatedAtUtc);
    }

    public Task<IReadOnlyList<StoredMessagingMessage>> ReadMessagesAsync(
        Guid subjectId,
        ChatModule module,
        Guid conversationId,
        Guid actorProfileId,
        int limit = 50,
        CancellationToken cancellationToken = default) =>
        ReadMessagesBeforeAsync(subjectId, module, conversationId, actorProfileId, null, limit, cancellationToken);

    public async Task<IReadOnlyList<StoredMessagingMessage>> ReadMessagesBeforeAsync(
        Guid subjectId,
        ChatModule module,
        Guid conversationId,
        Guid actorProfileId,
        DateTimeOffset? beforeUtc,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moduleKey = ToModuleKey(module);
        if (moduleKey is null ||
            subjectId == Guid.Empty ||
            conversationId == Guid.Empty ||
            actorProfileId == Guid.Empty ||
            limit is < 1 or > 100)
        {
            return [];
        }

        IReadOnlyList<MessageRow> rows;
        if (beforeUtc is null)
        {
            rows = await db.Database.SqlQuery<MessageRow>($"""
                SELECT message_id AS "MessageId",
                    sender_module_profile_id AS "SenderProfileId",
                    text AS "Text",
                    created_at_utc AS "CreatedAtUtc"
                FROM andril_chat.read_messages(
                    {subjectId},
                    {moduleKey},
                    {conversationId},
                    {actorProfileId},
                    {limit})
                """).ToListAsync(cancellationToken);
        }
        else
        {
            var utc = beforeUtc.Value.ToUniversalTime();
            rows = await db.Database.SqlQuery<MessageRow>($"""
                SELECT message_id AS "MessageId",
                    sender_module_profile_id AS "SenderProfileId",
                    text AS "Text",
                    created_at_utc AS "CreatedAtUtc"
                FROM andril_chat.read_messages_before(
                    {subjectId},
                    {moduleKey},
                    {conversationId},
                    {actorProfileId},
                    {utc},
                    {limit})
                """).ToListAsync(cancellationToken);
        }

        return rows
            .Select(r => new StoredMessagingMessage(
                r.MessageId,
                conversationId,
                module,
                r.SenderProfileId,
                r.Text,
                r.CreatedAtUtc))
            .ToArray();
    }

    public async Task<bool> RecordMessageReceiptAsync(
        Guid subjectId,
        ChatModule module,
        Guid conversationId,
        Guid actorProfileId,
        Guid messageId,
        string receiptKind,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moduleKey = ToModuleKey(module);
        var normalizedKind = receiptKind?.Trim().ToLowerInvariant();
        if (moduleKey is null ||
            subjectId == Guid.Empty ||
            conversationId == Guid.Empty ||
            actorProfileId == Guid.Empty ||
            messageId == Guid.Empty ||
            normalizedKind is not ("delivered" or "read"))
        {
            return false;
        }

        var now = _clock.GetUtcNow().ToUniversalTime();
        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.record_message_receipt(
                {subjectId},
                {moduleKey},
                {conversationId},
                {actorProfileId},
                {messageId},
                {normalizedKind},
                {now}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<StoredMessageReceipt>> ReadMessageReceiptsAsync(
        Guid subjectId,
        ChatModule module,
        Guid conversationId,
        Guid actorProfileId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moduleKey = ToModuleKey(module);
        if (moduleKey is null ||
            subjectId == Guid.Empty ||
            conversationId == Guid.Empty ||
            actorProfileId == Guid.Empty ||
            messageId == Guid.Empty)
        {
            return [];
        }

        return await db.Database.SqlQuery<StoredMessageReceipt>($"""
            SELECT reader_profile_id AS "ReaderProfileId",
                   delivered_at_utc AS "DeliveredAtUtc",
                   read_at_utc AS "ReadAtUtc"
            FROM andril_chat.read_message_receipts(
                {subjectId},
                {moduleKey},
                {conversationId},
                {actorProfileId},
                {messageId})
            """).ToListAsync(cancellationToken);
    }

    public async Task<bool> CreateCallSessionAsync(
        Guid callId,
        ChatModule module,
        Guid conversationId,
        string callType,
        string roomName,
        Guid callerSubjectId,
        Guid callerProfileId,
        Guid calleeProfileId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moduleKey = ToModuleKey(module);
        var typeKey = callType?.Trim().ToLowerInvariant();
        if (moduleKey is null ||
            callId == Guid.Empty ||
            conversationId == Guid.Empty ||
            callerSubjectId == Guid.Empty ||
            callerProfileId == Guid.Empty ||
            calleeProfileId == Guid.Empty ||
            callerProfileId == calleeProfileId ||
            typeKey is not ("audio" or "video") ||
            string.IsNullOrWhiteSpace(roomName))
        {
            return false;
        }

        var now = _clock.GetUtcNow().ToUniversalTime();
        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.create_call_session(
                {callId},
                {moduleKey},
                {conversationId},
                {typeKey},
                {roomName.Trim()},
                {callerSubjectId},
                {callerProfileId},
                {calleeProfileId},
                {now}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public async Task<StoredCallSession?> ReadCallSessionAsync(
        Guid subjectId,
        ChatModule module,
        Guid callId,
        Guid actorProfileId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moduleKey = ToModuleKey(module);
        if (moduleKey is null || subjectId == Guid.Empty || callId == Guid.Empty || actorProfileId == Guid.Empty)
            return null;

        var row = await db.Database.SqlQuery<CallSessionRow>($"""
            SELECT call_id AS "CallId",
                   conversation_id AS "ConversationId",
                   call_type AS "CallType",
                   room_name AS "RoomName",
                   caller_profile_id AS "CallerProfileId",
                   callee_profile_id AS "CalleeProfileId",
                   status AS "Status",
                   version AS "Version",
                   updated_at_utc AS "UpdatedAtUtc"
            FROM andril_chat.read_call_session({subjectId}, {moduleKey}, {callId}, {actorProfileId})
            """).SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : new StoredCallSession(
                row.CallId,
                module,
                row.ConversationId,
                row.CallType,
                row.RoomName,
                row.CallerProfileId,
                row.CalleeProfileId,
                row.Status,
                row.Version,
                row.UpdatedAtUtc);
    }

    public async Task<bool> TransitionCallSessionAsync(
        Guid callId,
        long expectedVersion,
        string nextStatus,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (callId == Guid.Empty || expectedVersion < 1 || string.IsNullOrWhiteSpace(nextStatus))
            return false;

        var now = _clock.GetUtcNow().ToUniversalTime();
        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.transition_call_session(
                {callId},
                {expectedVersion},
                {nextStatus.Trim().ToLowerInvariant()},
                {now}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public async Task<bool> TryRecordCallWebhookEventAsync(
        string providerEventId,
        string roomName,
        string eventKind,
        string fingerprint,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(providerEventId) ||
            string.IsNullOrWhiteSpace(roomName) ||
            string.IsNullOrWhiteSpace(fingerprint))
        {
            return false;
        }

        var now = _clock.GetUtcNow().ToUniversalTime();
        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.record_call_webhook_event(
                {providerEventId.Trim()},
                {roomName.Trim()},
                {eventKind.Trim().ToLowerInvariant()},
                {fingerprint.Trim()},
                {now}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    private static string? ToModuleKey(ChatModule module) => module switch
    {
        ChatModule.Learning => "learning",
        ChatModule.Hobbies => "hobbies",
        ChatModule.Social => "social",
        _ => null
    };

    private sealed record ConversationSummaryRow(
        Guid ConversationId,
        string Kind,
        Guid? GroupId,
        DateTimeOffset? LastMessageAtUtc,
        long UnreadCount);

    private sealed record MessageRow(
        Guid MessageId,
        Guid SenderProfileId,
        string Text,
        DateTimeOffset CreatedAtUtc);

    private sealed record CallSessionRow(
        Guid CallId,
        Guid ConversationId,
        string CallType,
        string RoomName,
        Guid CallerProfileId,
        Guid CalleeProfileId,
        string Status,
        long Version,
        DateTimeOffset UpdatedAtUtc);
}
