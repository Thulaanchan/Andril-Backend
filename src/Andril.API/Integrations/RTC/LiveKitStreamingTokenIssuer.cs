using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Andril.API.Integrations.RTC;

/// <summary>Issues room-scoped, short-lived LiveKit stream credentials after caller authorization.</summary>
internal sealed class LiveKitStreamingTokenIssuer(IConfiguration configuration, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    internal LiveKitRoomCredential IssueHostToken(string roomName, Guid profileId) =>
        Issue(roomName, profileId, host: true);

    internal LiveKitRoomCredential IssueViewerToken(string roomName, Guid profileId) =>
        Issue(roomName, profileId, host: false);

    private LiveKitRoomCredential Issue(string roomName, Guid profileId, bool host)
    {
        ArgumentNullException.ThrowIfNull(roomName);
        if (profileId == Guid.Empty || roomName.Length is < 1 or > 128
            || roomName.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new ArgumentException("Streaming room or profile is invalid.");

        var readiness = LiveKitReadinessInspector.Inspect(configuration);
        if (!readiness.Configured || !LiveStreamingRuntimePolicy.Read(configuration).IsConfigured)
            throw new InvalidOperationException("LiveKit streaming is unavailable.");

        var section = configuration.GetSection(LiveKitCallingOptions.SectionName);
        if (!section.Exists()) section = configuration.GetSection(LiveKitCallingOptions.AlternateSectionName);
        var apiKey = section["ApiKey"]!.Trim();
        var secret = section["ApiSecret"]!.Trim();
        var rtcEndpoint = new Uri(section["RtcEndpoint"]!.Trim(), UriKind.Absolute);
        var now = _clock.GetUtcNow().ToUniversalTime();
        var expires = now.AddSeconds(Math.Clamp(section.GetValue<int?>("ServerTokenLifetimeSeconds") ?? 60, 1, 300));
        var identity = profileId.ToString("N");
        var videoGrant = new Dictionary<string, object?>
        {
            ["room"] = roomName,
            ["roomJoin"] = true,
            ["roomCreate"] = false,
            ["roomAdmin"] = false,
            ["canPublish"] = host,
            ["canSubscribe"] = true,
            ["canPublishData"] = false
        };
        if (host) videoGrant["canPublishSources"] = new[] { "microphone", "camera" };

        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["iss"] = apiKey,
            ["sub"] = identity,
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = expires.ToUnixTimeSeconds(),
            ["video"] = videoGrant
        }));
        var signingInput = header + "." + payload;
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var token = signingInput + "." + Base64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput)));
        return new LiveKitRoomCredential(rtcEndpoint, roomName, identity, token, expires);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
