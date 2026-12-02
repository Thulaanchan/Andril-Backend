using Andril.Communication.Chat;
using Andril.Communication.Interfaces;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Communication;

public sealed record StoredMessageReceipt(
    Guid RecipientProfileId, DateTimeOffset DeliveredAtUtc, DateTimeOffset? ReadAtUtc);

public sealed record StoredMessagingMessage(
    Guid MessageId,
    Guid ConversationId,
    ChatModule Module,
    Guid SenderProfileId,
    string Text,
    DateTimeOffset CreatedAtUtc);

/// <summary>
/// Runtime PostgreSQL repository over `andril_chat` (`MessagingStoreDbContext`) for
/// `B03-T26` & `B03-T27`. Enforces verified subject ownership, participant isolation,
/// MoodTone fail-closed policy (including DB constraint), and active module standing.
/// </summary>
public sealed class PostgresMessagingStore(
    MessagingStoreDbContext db,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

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
        // Domain-level MoodTone fail-closed check (rejects Learning, Hobbies, and unapproved Social tones):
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

        // Return the committed canonical row on retries, including its original timestamp.
        var canonical = await db.Database.SqlQuery<MessageRow>($"""
            SELECT message_id AS "MessageId", sender_module_profile_id AS "SenderProfileId",
                text AS "Text", created_at_utc AS "CreatedAtUtc"
            FROM andril_chat.read_message({subjectId}, {moduleKey}, {conversationId}, {senderProfileId}, {messageId})
            """).SingleOrDefaultAsync(cancellationToken);
        return canonical is null ? null : new StoredMessagingMessage(
            canonical.MessageId, conversationId, module, canonical.SenderProfileId, canonical.Text, canonical.CreatedAtUtc);
    }

    public async Task<IReadOnlyList<StoredMessagingMessage>> ReadMessagesAsync(
        Guid subjectId,
        ChatModule module,
        Guid conversationId,
        Guid actorProfileId,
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

        var rows = await db.Database.SqlQuery<MessageRow>($"""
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


    public async Task<bool> RecordReceiptAsync(
        Guid subjectId, ChatModule module, Guid conversationId, Guid actorProfileId,
        Guid messageId, bool read, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moduleKey = ToModuleKey(module);
        if (moduleKey is null || subjectId == Guid.Empty || conversationId == Guid.Empty
            || actorProfileId == Guid.Empty || messageId == Guid.Empty)
            return false;

        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.record_message_receipt(
                {subjectId}, {moduleKey}, {conversationId}, {actorProfileId}, {messageId}, {read}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<StoredMessageReceipt>> ReadReceiptsAsync(
        Guid subjectId, ChatModule module, Guid conversationId, Guid actorProfileId,
        Guid messageId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moduleKey = ToModuleKey(module);
        if (moduleKey is null || subjectId == Guid.Empty || conversationId == Guid.Empty
            || actorProfileId == Guid.Empty || messageId == Guid.Empty)
            return [];

        return await db.Database.SqlQuery<StoredMessageReceipt>($"""
            SELECT recipient_module_profile_id AS "RecipientProfileId",
                delivered_at_utc AS "DeliveredAtUtc", read_at_utc AS "ReadAtUtc"
            FROM andril_chat.read_message_receipts(
                {subjectId}, {moduleKey}, {conversationId}, {actorProfileId}, {messageId})
            """).ToListAsync(cancellationToken);
    }

    private static string? ToModuleKey(ChatModule module) => module switch
    {
        ChatModule.Learning => "learning",
        ChatModule.Hobbies => "hobbies",
        ChatModule.Social => "social",
        _ => null
    };

    private sealed record MessageRow(
        Guid MessageId,
        Guid SenderProfileId,
        string Text,
        DateTimeOffset CreatedAtUtc);
}
