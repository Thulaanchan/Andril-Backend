using System.Security.Cryptography;
using System.Text;

namespace Andril.Economy.Payments;

public enum WebhookVerificationDecision
{
    Verified = 0,
    UnconfiguredSecret = 1,
    InvalidHeader = 2,
    TimestampOutsideWindow = 3,
    InvalidSignature = 4,
    DuplicateReplay = 5,
    PayloadMismatch = 6
}

public sealed record WebhookSignatureVerificationOptions
{
    public TimeSpan MaxTimestampSkew { get; init; } = TimeSpan.FromMinutes(5);

    public string SchemeVersion { get; init; } = "v1";
}

public sealed record WebhookVerificationOutcome(
    WebhookVerificationDecision Decision,
    DateTimeOffset? SignedTimestamp = null,
    string? ErrorCode = null)
{
    public bool IsVerified => Decision == WebhookVerificationDecision.Verified;
}

/// <summary>
/// Provider-independent constant-time HMAC-SHA256 webhook signature verifier with replay-window protection.
/// Never logs or exposes signing secret values.
/// </summary>
public static class HmacSha256WebhookVerifier
{
    public static string ComputeTimestampedSignatureHeader(
        string signingSecret,
        long unixTimestampSeconds,
        ReadOnlySpan<byte> rawBody,
        string schemeVersion = "v1")
    {
        if (string.IsNullOrWhiteSpace(signingSecret))
            throw new ArgumentException("A non-empty webhook signing secret is required.", nameof(signingSecret));
        if (string.IsNullOrWhiteSpace(schemeVersion))
            throw new ArgumentException("A signature scheme version is required.", nameof(schemeVersion));

        var payload = BuildSignedPayload(unixTimestampSeconds, rawBody);
        var key = Encoding.UTF8.GetBytes(signingSecret);
        var mac = HMACSHA256.HashData(key, payload);
        return $"t={unixTimestampSeconds},{schemeVersion}={Convert.ToHexStringLower(mac)}";
    }

    public static WebhookVerificationOutcome VerifyTimestampedPayload(
        string? signingSecret,
        string? signatureHeader,
        ReadOnlySpan<byte> rawBody,
        DateTimeOffset nowUtc,
        WebhookSignatureVerificationOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(signingSecret))
            return new(WebhookVerificationDecision.UnconfiguredSecret, null, "webhook_secret_unconfigured");

        options ??= new();
        if (rawBody.IsEmpty || string.IsNullOrWhiteSpace(signatureHeader))
            return new(WebhookVerificationDecision.InvalidHeader, null, "webhook_signature_missing");

        if (!TryParseSignatureHeader(signatureHeader, options.SchemeVersion, out var unixSeconds, out var candidateSignatures))
            return new(WebhookVerificationDecision.InvalidHeader, null, "webhook_signature_malformed");

        DateTimeOffset signedAt;
        try
        {
            signedAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return new(WebhookVerificationDecision.TimestampOutsideWindow, null, "webhook_timestamp_out_of_range");
        }

        var skew = nowUtc - signedAt;
        if (skew < -options.MaxTimestampSkew || skew > options.MaxTimestampSkew)
            return new(WebhookVerificationDecision.TimestampOutsideWindow, signedAt, "webhook_timestamp_expired");

        var expectedPayload = BuildSignedPayload(unixSeconds, rawBody);
        var keyBytes = Encoding.UTF8.GetBytes(signingSecret);
        var expectedMac = HMACSHA256.HashData(keyBytes, expectedPayload);

        foreach (var candidateHex in candidateSignatures)
        {
            byte[] decoded;
            try
            {
                decoded = Convert.FromHexString(candidateHex);
            }
            catch (FormatException)
            {
                continue;
            }

            if (decoded.Length == expectedMac.Length
                && CryptographicOperations.FixedTimeEquals(decoded, expectedMac))
            {
                return new(WebhookVerificationDecision.Verified, signedAt);
            }
        }

        return new(WebhookVerificationDecision.InvalidSignature, signedAt, "webhook_signature_mismatch");
    }

    private static byte[] BuildSignedPayload(long unixTimestampSeconds, ReadOnlySpan<byte> rawBody)
    {
        var prefix = Encoding.UTF8.GetBytes($"{unixTimestampSeconds}.");
        var buffer = new byte[prefix.Length + rawBody.Length];
        prefix.CopyTo(buffer, 0);
        rawBody.CopyTo(buffer.AsSpan(prefix.Length));
        return buffer;
    }

    private static bool TryParseSignatureHeader(
        string header,
        string expectedScheme,
        out long unixTimestampSeconds,
        out List<string> signatures)
    {
        unixTimestampSeconds = 0;
        signatures = [];
        var hasTimestamp = false;

        foreach (var segment in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = segment.IndexOf('=');
            if (eq <= 0 || eq == segment.Length - 1)
                return false;

            var key = segment[..eq].Trim();
            var value = segment[(eq + 1)..].Trim();
            if (string.Equals(key, "t", StringComparison.Ordinal))
            {
                if (hasTimestamp || !long.TryParse(value, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out unixTimestampSeconds))
                    return false;
                hasTimestamp = true;
            }
            else if (string.Equals(key, expectedScheme, StringComparison.Ordinal))
            {
                if (value.Length == 64)
                    signatures.Add(value);
            }
        }

        return hasTimestamp && signatures.Count > 0;
    }
}

public interface IWebhookReplayGuard
{
    bool TryReserve(string provider, string eventId, string intentHash, DateTimeOffset observedAtUtc, out WebhookVerificationDecision rejectionReason);
}

/// <summary>
/// Bounded thread-safe idempotency/replay detector for verified webhook event identifiers and intent hashes.
/// </summary>
public sealed class InMemoryWebhookReplayGuard : IWebhookReplayGuard
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _seen = new(StringComparer.Ordinal);

    public bool TryReserve(
        string provider,
        string eventId,
        string intentHash,
        DateTimeOffset observedAtUtc,
        out WebhookVerificationDecision rejectionReason)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(intentHash))
        {
            rejectionReason = WebhookVerificationDecision.InvalidHeader;
            return false;
        }

        var key = $"{provider.Trim()}:{eventId.Trim()}";
        lock (_gate)
        {
            if (_seen.TryGetValue(key, out var priorHash))
            {
                rejectionReason = string.Equals(priorHash, intentHash, StringComparison.Ordinal)
                    ? WebhookVerificationDecision.DuplicateReplay
                    : WebhookVerificationDecision.PayloadMismatch;
                return false;
            }

            _seen[key] = intentHash;
            rejectionReason = WebhookVerificationDecision.Verified;
            return true;
        }
    }
}
