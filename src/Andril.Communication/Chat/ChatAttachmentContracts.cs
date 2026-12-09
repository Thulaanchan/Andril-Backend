namespace Andril.Communication.Chat;

public enum ChatAttachmentState { Initiated, Quarantined, Clean, Rejected, Expired }
public enum ChatAttachmentScanState { Pending, Clean, Rejected, Unavailable }

/// <summary>Explicitly configured private attachment limits. Empty configuration denies all initiation.</summary>
public sealed record ChatAttachmentPolicy(bool Enabled, long MaximumBytes, IReadOnlySet<string> AllowedMediaTypes)
{
    private static readonly IReadOnlySet<string> SupportedSignatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg", "image/png", "image/gif", "image/webp", "application/pdf"
    };

    public static ChatAttachmentPolicy Create(bool enabled, long maximum, IEnumerable<string> configuredMediaTypes)
    {
        ArgumentNullException.ThrowIfNull(configuredMediaTypes);
        var values = configuredMediaTypes.Select(x => x?.Trim() ?? "").ToArray();
        if (!enabled || maximum <= 0 || values.Length == 0 || values.Any(string.IsNullOrWhiteSpace)
            || values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length
            || values.Any(x => !SupportedSignatures.Contains(x)))
            return new ChatAttachmentPolicy(false, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        return new ChatAttachmentPolicy(true, maximum, values.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    public bool AllowsUpload(long length, string declaredMediaType, ReadOnlySpan<byte> contentPrefix) =>
        Enabled && length > 0 && length <= MaximumBytes
        && AllowedMediaTypes.Contains(declaredMediaType)
        && DetectMediaType(contentPrefix) is { } detected
        && string.Equals(detected, declaredMediaType, StringComparison.OrdinalIgnoreCase);

    public static string? DetectMediaType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff) return "image/jpeg";
        if (bytes.Length >= 6 && (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8))) return "image/gif";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        if (bytes.Length >= 5 && bytes[..5].SequenceEqual("%PDF-"u8)) return "application/pdf";
        return null;
    }

    public static bool IsAccessible(ChatAttachmentState state, ChatAttachmentScanState scanState) =>
        state == ChatAttachmentState.Clean && scanState == ChatAttachmentScanState.Clean;
}

/// <summary>Implementations must use private/quarantine storage and never return a public object URL.</summary>
public interface IPrivateChatAttachmentStorage
{
    Task<string?> StoreQuarantinedAsync(Guid attachmentId, Stream content, CancellationToken cancellationToken);
    Task<Stream?> OpenAuthorizedReadAsync(string privateObjectKey, CancellationToken cancellationToken);
    Task<bool> DeleteAsync(string privateObjectKey, CancellationToken cancellationToken);
}

/// <summary>No scanner is considered successful unless the configured provider returns an explicit clean verdict.</summary>
public interface IChatAttachmentMalwareScanner
{
    Task<ChatAttachmentScanState> ScanAsync(Stream content, CancellationToken cancellationToken);
}
