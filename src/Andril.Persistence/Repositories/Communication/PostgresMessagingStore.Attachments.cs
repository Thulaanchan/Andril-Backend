using Andril.Communication.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Communication;

public sealed record StoredChatAttachment(
    Guid AttachmentId, ChatModule Module, Guid ConversationId, Guid OwnerProfileId,
    string PrivateObjectKey, string OriginalFileName, string? DetectedMediaType,
    long ByteLength, string? Sha256, DateTimeOffset? RetentionUntilUtc, long Version);

public sealed partial class PostgresMessagingStore
{
    public async Task<Guid?> InitiateChatAttachmentAsync(Guid subjectId, ChatModule module,
        Guid conversationId, Guid profileId, Guid attachmentId, Guid idempotencyKey,
        string fingerprint, string objectKey, string fileName, string mediaType,
        DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default)
    {
        var key = ToModuleKey(module);
        if (key is null || subjectId == Guid.Empty || conversationId == Guid.Empty ||
            profileId == Guid.Empty || attachmentId == Guid.Empty || idempotencyKey == Guid.Empty ||
            fingerprint.Length != 64 || objectKey.Length > 512 || string.IsNullOrWhiteSpace(fileName) ||
            fileName.Length > 255 || string.IsNullOrWhiteSpace(mediaType) || mediaType.Length > 128 ||
            expiresAtUtc <= _clock.GetUtcNow()) return null;
        await using var lease = await BeginGrantAsync(new("initiate_attachment", subjectId, key,
            profileId, conversationId, attachmentId, idempotencyKey.ToString("D"), fingerprint), cancellationToken);
        if (lease is null) return null;
        var now = _clock.GetUtcNow().ToUniversalTime();
        var created = await db.Database.SqlQuery<Guid?>($"""
            SELECT andril_chat.initiate_chat_attachment({subjectId},{key},{conversationId},{profileId},
                {attachmentId},{idempotencyKey},{fingerprint},{objectKey},{fileName},{mediaType},{now},{expiresAtUtc})
                AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return created;
    }

    public async Task<bool> CompleteChatAttachmentAsync(Guid subjectId, ChatModule module,
        Guid conversationId, Guid profileId, Guid attachmentId, string? detectedType,
        long byteLength, string? sha256, string scanState, DateTimeOffset? retentionUntilUtc = null,
        CancellationToken cancellationToken = default)
    {
        var key = ToModuleKey(module);
        var scan = scanState?.Trim().ToLowerInvariant();
        if (key is null || subjectId == Guid.Empty || conversationId == Guid.Empty ||
            profileId == Guid.Empty || attachmentId == Guid.Empty || byteLength < 0 ||
            scan is not ("clean" or "rejected" or "unavailable")) return false;
        await using var lease = await BeginGrantAsync(new("complete_attachment", subjectId, key,
            profileId, conversationId, attachmentId), cancellationToken);
        if (lease is null) return false;
        var completed = await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.complete_chat_attachment({subjectId},{key},{conversationId},{profileId},
                {attachmentId},{detectedType},{byteLength},{sha256},{scan},
                {_clock.GetUtcNow().ToUniversalTime()},{retentionUntilUtc})
                AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return completed;
    }

    public async Task<bool> MarkChatAttachmentQuarantinedAsync(Guid subjectId, ChatModule module,
        Guid conversationId, Guid profileId, Guid attachmentId, CancellationToken cancellationToken = default)
    {
        var key = ToModuleKey(module);
        if (key is null || subjectId == Guid.Empty || conversationId == Guid.Empty ||
            profileId == Guid.Empty || attachmentId == Guid.Empty) return false;
        await using var lease = await BeginGrantAsync(new("complete_attachment", subjectId, key,
            profileId, conversationId, attachmentId), cancellationToken);
        if (lease is null) return false;
        var marked = await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.mark_chat_attachment_quarantined({subjectId},{key},{conversationId},
                {profileId},{attachmentId},{_clock.GetUtcNow().ToUniversalTime()}) AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return marked;
    }

    public async Task<StoredChatAttachment?> ReadChatAttachmentAsync(Guid subjectId, ChatModule module,
        Guid conversationId, Guid profileId, Guid attachmentId, CancellationToken cancellationToken = default)
    {
        var key = ToModuleKey(module);
        if (key is null || subjectId == Guid.Empty || conversationId == Guid.Empty ||
            profileId == Guid.Empty || attachmentId == Guid.Empty) return null;
        await using var lease = await BeginGrantAsync(new("read_attachment", subjectId, key,
            profileId, conversationId, attachmentId), cancellationToken);
        if (lease is null) return null;
        var row = await db.Database.SqlQuery<ChatAttachmentRow>($"""
            SELECT attachment_id AS "AttachmentId",module AS "Module",conversation_id AS "ConversationId",
                owner_profile_id AS "OwnerProfileId",private_object_key AS "PrivateObjectKey",
                original_file_name AS "OriginalFileName",detected_media_type AS "DetectedMediaType",
                byte_length AS "ByteLength",sha256 AS "Sha256",retention_until_utc AS "RetentionUntilUtc",
                version AS "Version"
            FROM andril_chat.read_chat_attachment({subjectId},{key},{conversationId},{profileId},{attachmentId})
            """).SingleOrDefaultAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return row is null ? null : new StoredChatAttachment(row.AttachmentId,
            row.Module switch { "learning" => ChatModule.Learning, "hobbies" => ChatModule.Hobbies, _ => ChatModule.Social },
            row.ConversationId,row.OwnerProfileId,row.PrivateObjectKey,row.OriginalFileName,
            row.DetectedMediaType,row.ByteLength,row.Sha256,row.RetentionUntilUtc,row.Version);
    }

    public async Task<bool> AssociateChatAttachmentAsync(Guid subjectId, ChatModule module,
        Guid conversationId, Guid profileId, Guid messageId, Guid attachmentId,
        CancellationToken cancellationToken = default)
    {
        var key = ToModuleKey(module);
        if (key is null || subjectId == Guid.Empty || conversationId == Guid.Empty ||
            profileId == Guid.Empty || messageId == Guid.Empty || attachmentId == Guid.Empty) return false;
        await using var lease = await BeginGrantAsync(new("associate_attachment", subjectId, key,
            profileId, conversationId, attachmentId, messageId.ToString("D")), cancellationToken);
        if (lease is null) return false;
        var associated = await db.Database.SqlQuery<bool>($"""
            SELECT andril_chat.associate_chat_attachment({subjectId},{key},{conversationId},{profileId},
                {messageId},{attachmentId},{_clock.GetUtcNow().ToUniversalTime()}) AS "Value"
            """).SingleAsync(cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return associated;
    }

    private sealed record ChatAttachmentRow(Guid AttachmentId, string Module, Guid ConversationId,
        Guid OwnerProfileId, string PrivateObjectKey, string OriginalFileName, string? DetectedMediaType,
        long ByteLength, string? Sha256, DateTimeOffset? RetentionUntilUtc, long Version);
}
