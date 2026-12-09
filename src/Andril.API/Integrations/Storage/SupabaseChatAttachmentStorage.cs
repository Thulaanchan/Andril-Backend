using Andril.Communication.Chat;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Andril.API.Integrations.Storage;

/// <summary>Stores chat bytes only in the approved private quarantine bucket.</summary>
internal sealed class SupabaseChatAttachmentStorage(
    ISupabasePrivateStorageClient client,
    IOptionsMonitor<SupabaseBucketStorageOptions> options,
    IConfiguration configuration) : IPrivateChatAttachmentStorage
{
    internal const string Bucket = "andril-chat-attachments-private";
    internal const string OptionsName = "ChatAttachments";
    private const string ObjectPrefix = "quarantine/";

    public async Task<string?> StoreQuarantinedAsync(
        Guid attachmentId, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (attachmentId == Guid.Empty || !content.CanRead) return null;
        var policy = Andril.API.Communication.ChatAttachmentPolicyConfiguration.Read(configuration);
        var storage = options.Get(OptionsName);
        if (!policy.Enabled || !storage.TryResolveTrustedOrigin(Bucket, out var origin) || origin is null)
            return null;

        await using var buffer = new MemoryStream();
        var scratch = new byte[81920];
        while (true)
        {
            var read = await content.ReadAsync(scratch, cancellationToken);
            if (read == 0) break;
            if (buffer.Length + read > policy.MaximumBytes) return null;
            await buffer.WriteAsync(scratch.AsMemory(0, read), cancellationToken);
        }
        if (buffer.Length == 0) return null;

        var key = ObjectPrefix + attachmentId.ToString("N");
        var uploaded = await client.UploadAsync(origin, storage.SecretKey!, Bucket, key,
            buffer.ToArray(), "application/octet-stream", cancellationToken);
        if (uploaded.Status == StorageOperationStatus.Success) return key;
        if (uploaded.Status != StorageOperationStatus.Conflict) return null;

        var bytes = buffer.ToArray();
        var existing = await client.ReadAsync(origin, storage.SecretKey!, Bucket, key,
            bytes.Length, "application/octet-stream", cancellationToken);
        return existing.Status == StorageOperationStatus.Success
            && existing.Bytes.Length == bytes.Length
            && CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(existing.Bytes), SHA256.HashData(bytes))
            ? key : null;
    }

    public async Task<Stream?> OpenAuthorizedReadAsync(string privateObjectKey, CancellationToken cancellationToken)
    {
        if (!TryParseKey(privateObjectKey, out var attachmentId)) return null;
        var policy = Andril.API.Communication.ChatAttachmentPolicyConfiguration.Read(configuration);
        var storage = options.Get(OptionsName);
        if (!policy.Enabled || !storage.TryResolveTrustedOrigin(Bucket, out var origin) || origin is null)
            return null;
        var read = await client.ReadAsync(origin, storage.SecretKey!, Bucket,
            ObjectPrefix + attachmentId.ToString("N"), checked((int)Math.Min(policy.MaximumBytes, int.MaxValue)),
            "application/octet-stream", cancellationToken);
        return read.Status == StorageOperationStatus.Success && read.Bytes.Length > 0
            ? new MemoryStream(read.Bytes, writable: false)
            : null;
    }

    public async Task<bool> DeleteAsync(string privateObjectKey, CancellationToken cancellationToken)
    {
        if (!TryParseKey(privateObjectKey, out var attachmentId)) return false;
        var storage = options.Get(OptionsName);
        if (!storage.TryResolveTrustedOrigin(Bucket, out var origin) || origin is null) return false;
        var result = await client.DeleteAsync(origin, storage.SecretKey!, Bucket,
            ObjectPrefix + attachmentId.ToString("N"), cancellationToken);
        return result is StorageOperationStatus.Success or StorageOperationStatus.NotFound;
    }

    private static bool TryParseKey(string? key, out Guid attachmentId)
    {
        attachmentId = Guid.Empty;
        return key is { Length: 43 } && key.StartsWith(ObjectPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(key[ObjectPrefix.Length..], "N", out attachmentId)
            && attachmentId != Guid.Empty;
    }
}
