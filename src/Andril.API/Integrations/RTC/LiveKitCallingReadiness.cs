using System.Text;
using Microsoft.Extensions.Configuration;

namespace Andril.API.Integrations.RTC;

/// <summary>
/// Server-only LiveKit calling configuration. Fails closed by default until
/// LiveKit:Enabled (or Communication:LiveKit:Enabled) is explicitly true with
/// valid endpoints, API key and >= 256-bit API secret.
/// </summary>
public sealed class LiveKitCallingOptions
{
    public const string SectionName = "Communication:LiveKit";
    public const string AlternateSectionName = "LiveKit";

    public bool Enabled { get; init; }
    public string ApiEndpoint { get; init; } = string.Empty;
    public string RtcEndpoint { get; init; } = string.Empty;
    public string ApiKey { get; init; } = string.Empty;
    public string ApiSecret { get; init; } = string.Empty;
    public int ServerTokenLifetimeSeconds { get; init; } = 60;
    public int RequestTimeoutSeconds { get; init; } = 20;

    public override string ToString() => "LiveKitCallingOptions [credentials omitted]";
}

public sealed record LiveKitReadinessReport(
    bool Enabled,
    bool Configured,
    string ReadinessState,
    string? BlockingReason);

public static class LiveKitReadinessInspector
{
    public static LiveKitReadinessReport Inspect(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(LiveKitCallingOptions.SectionName);
        if (!section.Exists())
        {
            section = configuration.GetSection(LiveKitCallingOptions.AlternateSectionName);
        }

        var enabled = section.GetValue<bool>("Enabled");
        if (!enabled)
        {
            return new LiveKitReadinessReport(
                Enabled: false,
                Configured: false,
                ReadinessState: "fail_closed_disabled",
                BlockingReason: "LiveKit calling is disabled by configuration.");
        }

        var apiEndpointRaw = section["ApiEndpoint"];
        var rtcEndpointRaw = section["RtcEndpoint"];
        var apiKey = section["ApiKey"];
        var apiSecret = section["ApiSecret"];
        var tokenLifetimeSeconds = section.GetValue<int?>("ServerTokenLifetimeSeconds") ?? 60;
        var requestTimeoutSeconds = section.GetValue<int?>("RequestTimeoutSeconds") ?? 20;

        if (!TryValidateEndpoint(apiEndpointRaw, secureScheme: "https", loopbackScheme: "http"))
        {
            return Blocked("LiveKit ApiEndpoint must be an absolute https URI (or loopback http) with root path and no query or credentials.");
        }

        if (!TryValidateEndpoint(rtcEndpointRaw, secureScheme: "wss", loopbackScheme: "ws"))
        {
            return Blocked("LiveKit RtcEndpoint must be an absolute wss URI (or loopback ws) with root path and no query or credentials.");
        }

        if (string.IsNullOrWhiteSpace(apiKey) || LooksPlaceholder(apiKey))
        {
            return Blocked("LiveKit ApiKey is missing or uses an unapproved placeholder.");
        }

        if (string.IsNullOrWhiteSpace(apiSecret) || LooksPlaceholder(apiSecret) || Encoding.UTF8.GetByteCount(apiSecret) < 32)
        {
            return Blocked("LiveKit ApiSecret must be a non-placeholder secret of at least 32 UTF-8 bytes.");
        }

        if (tokenLifetimeSeconds is < 1 or > 300)
        {
            return Blocked("LiveKit ServerTokenLifetimeSeconds must be between 1 and 300.");
        }

        if (requestTimeoutSeconds is < 1 or > 30)
        {
            return Blocked("LiveKit RequestTimeoutSeconds must be between 1 and 30.");
        }

        return new LiveKitReadinessReport(
            Enabled: true,
            Configured: true,
            ReadinessState: "ready_configured",
            BlockingReason: null);
    }

    private static LiveKitReadinessReport Blocked(string reason) =>
        new(
            Enabled: true,
            Configured: false,
            ReadinessState: "blocked_invalid_configuration",
            BlockingReason: reason);

    private static bool TryValidateEndpoint(string? raw, string secureScheme, string loopbackScheme)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsolutePath != "/")
        {
            return false;
        }

        return string.Equals(uri.Scheme, secureScheme, StringComparison.Ordinal) ||
            (string.Equals(uri.Scheme, loopbackScheme, StringComparison.Ordinal) && uri.IsLoopback);
    }

    private static bool LooksPlaceholder(string value)
    {
        var normalized = value.Trim();
        return normalized.Contains("replace", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("placeholder", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("changeme", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("devkey", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("secret", StringComparison.OrdinalIgnoreCase);
    }
}
