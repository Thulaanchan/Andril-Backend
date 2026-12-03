using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Andril.API.Integrations.RTC;

public sealed record LiveKitRoomCredential(
    Uri RtcEndpoint,
    string RoomName,
    string Identity,
    string Token,
    DateTimeOffset ExpiresAtUtc)
{
    public override string ToString() => "LiveKitRoomCredential [token omitted]";
}

public sealed record VerifiedLiveKitWebhookEvent(
    string EventId,
    string EventKind,
    string RoomName,
    string? ParticipantIdentity,
    string Fingerprint);

/// <summary>
/// Production config-gated LiveKit calling HTTP Twirp + token minting + webhook verifier (`B05-T14`).
/// Strictly fails closed unless `Communication:LiveKit:Enabled = true` and credentials pass
/// `LiveKitReadinessInspector.Inspect(...)`.
/// </summary>
public sealed class LiveKitCallingClient(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    TimeProvider? clock = null)
{
    public const string HttpClientName = "LiveKitCalling";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public bool IsConfigured => LiveKitReadinessInspector.Inspect(configuration).Configured;

    public static void AddHttpClient(IServiceCollection services, IConfiguration configuration)
    {
        var report = LiveKitReadinessInspector.Inspect(configuration);
        if (!report.Configured)
            return;

        var timeoutSeconds = ResolveSection(configuration).GetValue<int?>("RequestTimeoutSeconds") ?? 20;
        services.AddHttpClient(HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 30));
            client.DefaultRequestHeaders.Clear();
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
        .RedactLoggedHeaders(_ => true)
        .RemoveAllLoggers();
    }

    public async Task<bool> CreateOrGetRoomAsync(string roomName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = RequireConfiguredOptions();
        return await PostTwirpAsync(
            options,
            "CreateRoom",
            JsonSerializer.Serialize(new { name = roomName, empty_timeout = 300, max_participants = 2 }),
            new { roomCreate = true, roomAdmin = true },
            cancellationToken);
    }

    public async Task<bool> CloseRoomAsync(string roomName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = RequireConfiguredOptions();
        return await PostTwirpAsync(
            options,
            "DeleteRoom",
            JsonSerializer.Serialize(new { room = roomName }),
            new { roomCreate = true, roomAdmin = true },
            cancellationToken);
    }

    public LiveKitRoomCredential IssueParticipantToken(string roomName, string identity, string callType)
    {
        var options = RequireConfiguredOptions();
        var now = _clock.GetUtcNow().ToUniversalTime();
        var exp = now.AddSeconds(Math.Clamp(options.ServerTokenLifetimeSeconds, 1, 300));
        var jwt = MintJwt(
            options.ApiKey,
            options.ApiSecret,
            identity,
            now,
            exp,
            new
            {
                room = roomName,
                roomJoin = true,
                roomCreate = false,
                canPublish = true,
                canSubscribe = true,
                canPublishData = false,
                canPublishSources = callType.Equals("video", StringComparison.OrdinalIgnoreCase)
                    ? new[] { "microphone", "camera" }
                    : new[] { "microphone" }
            });

        return new LiveKitRoomCredential(
            new Uri(options.RtcEndpoint, UriKind.Absolute),
            roomName,
            identity,
            jwt,
            exp);
    }

    public VerifiedLiveKitWebhookEvent? VerifyWebhook(ReadOnlySpan<byte> rawBody, string? authorizationHeader)
    {
        var report = LiveKitReadinessInspector.Inspect(configuration);
        if (!report.Configured || rawBody.IsEmpty || string.IsNullOrWhiteSpace(authorizationHeader))
            return null;

        var options = RequireConfiguredOptions();
        var token = authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authorizationHeader["Bearer ".Length..].Trim()
            : authorizationHeader.Trim();

        var parts = token.Split('.');
        if (parts.Length != 3)
            return null;

        byte[] signatureBytes;
        try
        {
            signatureBytes = Base64UrlDecode(parts[2]);
        }
        catch (FormatException)
        {
            return null;
        }

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(options.ApiSecret));
        var expectedSig = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}"));
        if (!CryptographicOperations.FixedTimeEquals(expectedSig, signatureBytes))
            return null;

        JsonDocument claimsDoc;
        try
        {
            claimsDoc = JsonDocument.Parse(Base64UrlDecode(parts[1]));
        }
        catch (Exception)
        {
            return null;
        }

        using (claimsDoc)
        {
            var root = claimsDoc.RootElement;
            var iss = root.TryGetProperty("iss", out var issEl) ? issEl.GetString() : null;
            if (!string.Equals(iss, options.ApiKey, StringComparison.Ordinal))
                return null;

            var nowUnix = _clock.GetUtcNow().ToUnixTimeSeconds();
            if (root.TryGetProperty("exp", out var expEl) && expEl.TryGetInt64(out var expUnix) && expUnix < nowUnix - 30)
                return null;

            if (!root.TryGetProperty("sha256", out var shaEl) || shaEl.GetString() is not { } claimedSha)
                return null;

            var actualShaBase64 = Convert.ToBase64String(SHA256.HashData(rawBody));
            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(actualShaBase64),
                    Encoding.UTF8.GetBytes(claimedSha.Trim())))
            {
                return null;
            }
        }

        try
        {
            using var bodyDoc = JsonDocument.Parse(rawBody.ToArray());
            var root = bodyDoc.RootElement;
            var evt = root.TryGetProperty("event", out var evtEl) ? evtEl.GetString() : null;
            var evtId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var roomName = root.TryGetProperty("room", out var roomEl) && roomEl.TryGetProperty("name", out var rnEl)
                ? rnEl.GetString()
                : null;
            var participantIdentity = root.TryGetProperty("participant", out var pEl) && pEl.TryGetProperty("identity", out var piEl)
                ? piEl.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(evt) || string.IsNullOrWhiteSpace(evtId) || string.IsNullOrWhiteSpace(roomName))
                return null;

            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(rawBody));
            return new VerifiedLiveKitWebhookEvent(evtId.Trim(), evt.Trim(), roomName.Trim(), participantIdentity, fingerprint);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<bool> PostTwirpAsync(
        LiveKitCallingOptions options,
        string method,
        string jsonPayload,
        object videoGrant,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow().ToUniversalTime();
        var serverJwt = MintJwt(options.ApiKey, options.ApiSecret, null, now, now.AddSeconds(30), videoGrant);
        var endpoint = new Uri(new Uri(options.ApiEndpoint.TrimEnd('/') + "/"), $"twirp/livekit.RoomService/{method}");

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", serverJwt);
            req.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    private LiveKitCallingOptions RequireConfiguredOptions()
    {
        var report = LiveKitReadinessInspector.Inspect(configuration);
        if (!report.Configured)
            throw new InvalidOperationException(report.BlockingReason ?? "LiveKit calling is unavailable.");

        var section = ResolveSection(configuration);
        return new LiveKitCallingOptions
        {
            Enabled = true,
            ApiEndpoint = section["ApiEndpoint"]!.Trim(),
            RtcEndpoint = section["RtcEndpoint"]!.Trim(),
            ApiKey = section["ApiKey"]!.Trim(),
            ApiSecret = section["ApiSecret"]!.Trim(),
            ServerTokenLifetimeSeconds = section.GetValue<int?>("ServerTokenLifetimeSeconds") ?? 60,
            RequestTimeoutSeconds = section.GetValue<int?>("RequestTimeoutSeconds") ?? 20
        };
    }

    private static IConfigurationSection ResolveSection(IConfiguration configuration)
    {
        var section = configuration.GetSection(LiveKitCallingOptions.SectionName);
        return section.Exists() ? section : configuration.GetSection(LiveKitCallingOptions.AlternateSectionName);
    }

    private static string MintJwt(
        string apiKey,
        string apiSecret,
        string? subject,
        DateTimeOffset now,
        DateTimeOffset expiresAt,
        object videoGrant)
    {
        var headerJson = JsonSerializer.Serialize(new { alg = "HS256", typ = "JWT" });
        var claims = new Dictionary<string, object?>
        {
            ["iss"] = apiKey,
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = expiresAt.ToUnixTimeSeconds(),
            ["video"] = videoGrant
        };
        if (!string.IsNullOrWhiteSpace(subject))
            claims["sub"] = subject;

        var payloadJson = JsonSerializer.Serialize(claims);
        var signingInput = $"{Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson))}.{Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson))}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiSecret));
        var sig = hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput));
        return $"{signingInput}.{Base64UrlEncode(sig)}";
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = (padded.Length % 4) switch
        {
            2 => padded + "==",
            3 => padded + "=",
            _ => padded
        };
        return Convert.FromBase64String(padded);
    }
}
