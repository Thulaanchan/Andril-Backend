using Andril.Communication.Chat;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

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
    DateTimeOffset CreatedAtUtc,
    string? MoodTone = null);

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
public sealed partial class PostgresMessagingStore(
    MessagingStoreDbContext db,
    TimeProvider? clock = null,
    IChatOperationGrantIssuer? grantIssuer = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private async Task<GrantLease?> BeginGrantAsync(ChatOperationGrantScope scope,
        CancellationToken cancellationToken)
    {
        // Direct construction is used by historical superuser-only fixtures.
        // Production composition registers a required issuer and a restricted
        // Messaging login. RLS denies a restricted login with no valid grant.
        if (grantIssuer is null)
            return new GrantLease(null);

        var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var restrictedRuntime = await db.Database.SqlQuery<bool>($"""
                SELECT current_user = 'andril_chat_runtime'
                   AND session_user = current_user
                   AND NOT rolsuper AND NOT rolbypassrls
                   AND NOT rolcreatedb AND NOT rolcreaterole AND NOT rolreplication
                   AND NOT has_function_privilege(current_user,
                       'andril_chat.issue_operation_grant(text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint)',
                       'EXECUTE') AS "Value"
                FROM pg_catalog.pg_roles WHERE rolname = current_user
                """).SingleAsync(cancellationToken);
            if (!restrictedRuntime)
            {
                await tx.DisposeAsync();
                return null;
            }

            var backend = await db.Database.SqlQuery<BackendIdentity>($"""
                SELECT pg_backend_pid() AS "BackendPid",
                       txid_current() AS "TransactionId"
                """).SingleAsync(cancellationToken);
            var token = await grantIssuer.IssueAsync(scope, backend.BackendPid,
                backend.TransactionId, cancellationToken);
            if (token is null || token.Token == Guid.Empty)
            {
                await tx.DisposeAsync();
                return null;
            }

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.chat_grant', {token.Token.ToString("D")}, true),
                       set_config('andril.subject', {scope.SubjectId?.ToString("D") ?? ""}, true),
                       set_config('andril.account', {token.AccountId?.ToString("D") ?? ""}, true),
                       set_config('andril.module', {scope.Module ?? ""}, true),
                       set_config('andril.profile', {scope.ActorProfileId?.ToString("D") ?? ""}, true)
                """, cancellationToken);
            return new GrantLease(tx);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await tx.DisposeAsync();
            throw;
        }
        catch
        {
            await tx.DisposeAsync();
            return null;
        }
    }

    private sealed record BackendIdentity(int BackendPid, long TransactionId);

    private sealed class GrantLease(IDbContextTransaction? transaction) : IAsyncDisposable
    {
        public Task CommitAsync(CancellationToken cancellationToken) => transaction is null
            ? Task.CompletedTask
            : transaction.CommitAsync(cancellationToken);

        public ValueTask DisposeAsync() => transaction is null
            ? ValueTask.CompletedTask
            : transaction.DisposeAsync();
    }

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

        await using var lease = await BeginGrantAsync(new("list", subjectId, moduleKey, actorProfileId, null), cancellationToken);
        if (lease is null) return [];

        var rows = await db.Database.SqlQuery<ConversationSummaryRow>($"""
            SELECT conversation_id AS "ConversationId",
                   conversation_kind AS "Kind",
                   group_id AS "GroupId",
                   last_message_at_utc AS "LastMessageAtUtc",
                   unread_count AS "UnreadCount"
            FROM andril_chat.list_conversations({subjectId}, {moduleKey}, {actorProfileId}, {limit})
            """).ToListAsync(cancellationToken);

        await lease.CommitAsync(cancellationToken);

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

        await using var lease = await BeginGrantAsync(new("create_direct", subjectId, moduleKey,
            actorProfileId, conversationId, peerProfileId), cancellationToken);
        if (lease is null) return false;

        var created = await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.create_or_get_conversation(
                {subjectId},
                {moduleKey},
                {conversationId},
                {actorProfileId},
                {peerProfileId}) AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return created;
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

        await using var lease = await BeginGrantAsync(new("sync_group", subjectId, moduleKey,
            actorProfileId, conversationId, groupId, GroupId: groupId), cancellationToken);
        if (lease is null) return null;

        var resolved = await db.Database.SqlQuery<Guid?>($"""
            SELECT andril_chat.create_or_sync_group_conversation(
                {subjectId},
                {moduleKey},
                {conversationId},
                {groupId},
                {actorProfileId}) AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return resolved;
    }

    public async Task<StoredMessagingMessage?> AppendMessageAsync(
        Guid subjectId,
        ChatModule module,
        Guid conversationId,
        Guid senderProfileId,
        Guid messageId,
        string text,
        string? moodTone = null,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? approvedSocialMoodTones = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ChatTextMessageDraft.Create(module, conversationId, text, moodTone, approvedSocialMoodTones);

        var moduleKey = ToModuleKey(module)
            ?? throw new ArgumentOutOfRangeException(nameof(module), "Unsupported Chat module.");
        if (subjectId == Guid.Empty || messageId == Guid.Empty || senderProfileId == Guid.Empty)
            return null;

        await using var lease = await BeginGrantAsync(new("append", subjectId, moduleKey,
            senderProfileId, conversationId, messageId, moodTone), cancellationToken);
        if (lease is null) return null;

        if (moodTone is not null)
        {
            var moodToneAllowed = await db.Database.SqlQuery<bool>($"""
                SELECT andril_chat.social_mood_tone_allowed(
                    {moduleKey}, {conversationId}, {senderProfileId}, {messageId}, {moodTone}) AS "Value"
                """).SingleAsync(cancellationToken);
            if (!moodToneAllowed) return null;
        }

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
                mood_tone AS "MoodTone",
                created_at_utc AS "CreatedAtUtc"
            FROM andril_chat.read_message(
                {subjectId},
                {moduleKey},
                {conversationId},
                {senderProfileId},
                {messageId})
            """).SingleOrDefaultAsync(cancellationToken);

        await lease.CommitAsync(cancellationToken);

        return canonical is null
            ? null
            : new StoredMessagingMessage(
                canonical.MessageId,
                conversationId,
                module,
                canonical.SenderProfileId,
                canonical.Text,
                canonical.CreatedAtUtc,
                canonical.MoodTone);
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

        await using var lease = await BeginGrantAsync(new("read", subjectId, moduleKey,
            actorProfileId, conversationId), cancellationToken);
        if (lease is null) return [];

        IReadOnlyList<MessageRow> rows;
        if (beforeUtc is null)
        {
            rows = await db.Database.SqlQuery<MessageRow>($"""
                SELECT message_id AS "MessageId",
                    sender_module_profile_id AS "SenderProfileId",
                    text AS "Text",
                    mood_tone AS "MoodTone",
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
                    mood_tone AS "MoodTone",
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

        await lease.CommitAsync(cancellationToken);

        return rows
            .Select(r => new StoredMessagingMessage(
                r.MessageId,
                conversationId,
                module,
                r.SenderProfileId,
                r.Text,
                r.CreatedAtUtc,
                r.MoodTone))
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

        await using var lease = await BeginGrantAsync(new("receipt", subjectId, moduleKey,
            actorProfileId, conversationId, messageId), cancellationToken);
        if (lease is null) return false;

        var now = _clock.GetUtcNow().ToUniversalTime();
        var recorded = await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.record_message_receipt(
                {subjectId},
                {moduleKey},
                {conversationId},
                {actorProfileId},
                {messageId},
                {normalizedKind},
                {now}) AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return recorded;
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

        await using var lease = await BeginGrantAsync(new("read_receipts", subjectId, moduleKey,
            actorProfileId, conversationId, messageId), cancellationToken);
        if (lease is null) return [];

        var receipts = await db.Database.SqlQuery<StoredMessageReceipt>($"""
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
        await lease.CommitAsync(cancellationToken);
        return receipts;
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

        await using var lease = await BeginGrantAsync(new("create_call", callerSubjectId, moduleKey,
            callerProfileId, conversationId, callId), cancellationToken);
        if (lease is null) return false;

        var now = _clock.GetUtcNow().ToUniversalTime();
        var created = await db.Database.SqlQuery<bool>($"""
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
        await lease.CommitAsync(cancellationToken);
        return created;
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

        await using var lease = await BeginGrantAsync(new("read_call", subjectId, moduleKey,
            actorProfileId, null, callId), cancellationToken);
        if (lease is null) return null;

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

        await lease.CommitAsync(cancellationToken);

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

    public Task<bool> TransitionCallSessionAsync(
        Guid callId,
        long expectedVersion,
        string nextStatus,
        CancellationToken cancellationToken = default) =>
        TransitionCallSessionCoreAsync(new("transition_call", null, null, null,
            null, callId, nextStatus?.Trim().ToLowerInvariant()),
            callId, expectedVersion, nextStatus, cancellationToken);

    public Task<bool> TransitionCallSessionAuthorizedAsync(
        Guid subjectId, ChatModule module, Guid conversationId, Guid actorProfileId,
        Guid callId, long expectedVersion, string nextStatus,
        CancellationToken cancellationToken = default) =>
        TransitionCallSessionCoreAsync(new("transition_call", subjectId, ToModuleKey(module),
            actorProfileId, conversationId, callId, nextStatus?.Trim().ToLowerInvariant()),
            callId, expectedVersion, nextStatus, cancellationToken);

    private async Task<bool> TransitionCallSessionCoreAsync(
        ChatOperationGrantScope scope, Guid callId, long expectedVersion,
        string? nextStatus, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (callId == Guid.Empty || expectedVersion < 1 || string.IsNullOrWhiteSpace(nextStatus))
            return false;

        await using var lease = await BeginGrantAsync(scope, cancellationToken);
        if (lease is null) return false;

        var now = _clock.GetUtcNow().ToUniversalTime();
        var transitioned = await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.transition_call_session(
                {callId},
                {expectedVersion},
                {nextStatus.Trim().ToLowerInvariant()},
                {now}) AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return transitioned;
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

        await using var lease = await BeginGrantAsync(new("webhook", null, null, null,
            null, null, providerEventId.Trim(),
            $"{roomName.Trim()}\n{eventKind.Trim().ToLowerInvariant()}\n{fingerprint.Trim()}"), cancellationToken);
        if (lease is null) return false;

        var now = _clock.GetUtcNow().ToUniversalTime();
        var recorded = await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.record_call_webhook_event(
                {providerEventId.Trim()},
                {roomName.Trim()},
                {eventKind.Trim().ToLowerInvariant()},
                {fingerprint.Trim()},
                {now}) AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return recorded;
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
        string? MoodTone,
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
