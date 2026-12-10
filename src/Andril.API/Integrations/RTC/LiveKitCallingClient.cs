using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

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
            cancellationToken,
            treatConflictAsSuccess: true);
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
            cancellationToken,
            treatNotFoundAsSuccess: true);
    }

    public async Task<bool> CreateOrGetStreamingRoomAsync(
        string roomName, int participantLimit, CancellationToken cancellationToken = default)
    {
        if (participantLimit < 2 ||
            !roomName.StartsWith("andril-stream-", StringComparison.Ordinal) ||
            roomName.Length > 128)
            return false;
        cancellationToken.ThrowIfCancellationRequested();
        var options = RequireConfiguredOptions();
        return await PostTwirpAsync(options, "CreateRoom",
            JsonSerializer.Serialize(new { name = roomName, empty_timeout = 300, max_participants = participantLimit }),
            new { roomCreate = true, roomAdmin = true }, cancellationToken,
            treatConflictAsSuccess: true);
    }

    public async Task<bool> RemoveStreamingParticipantAsync(
        string roomName, string identity, CancellationToken cancellationToken = default)
    {
        if (!roomName.StartsWith("andril-stream-", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(identity) || identity.Length > 128)
            return false;
        cancellationToken.ThrowIfCancellationRequested();
        var options = RequireConfiguredOptions();
        return await PostTwirpAsync(options, "RemoveParticipant",
            JsonSerializer.Serialize(new { room = roomName, identity }),
            new { roomAdmin = true }, cancellationToken, treatNotFoundAsSuccess: true);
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

        try
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var validation = new TokenValidationParameters
            {
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.ApiSecret)),
                ValidateIssuer = true,
                ValidIssuer = options.ApiKey,
                ValidateAudience = false,
                RequireExpirationTime = true,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30),
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
            };
            var principal = handler.ValidateToken(token, validation, out var validatedToken);
            if (validatedToken is not JwtSecurityToken jwt ||
                jwt.ValidTo <= jwt.ValidFrom ||
                principal.FindFirst("sha256")?.Value is not { } claimedSha)
                return null;

            byte[] claimedDigest;
            try
            {
                claimedDigest = Convert.FromBase64String(claimedSha);
            }
            catch (FormatException)
            {
                return null;
            }

            var actualDigest = SHA256.HashData(rawBody);
            if (claimedDigest.Length != actualDigest.Length ||
                !CryptographicOperations.FixedTimeEquals(actualDigest, claimedDigest))
                return null;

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
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException or FormatException or InvalidOperationException or JsonException)
        {
            return null;
        }
    }

    private async Task<bool> PostTwirpAsync(
        LiveKitCallingOptions options,
        string method,
        string jsonPayload,
        object videoGrant,
        CancellationToken cancellationToken,
        bool treatNotFoundAsSuccess = false,
        bool treatConflictAsSuccess = false)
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
            return response.IsSuccessStatusCode
                || (treatNotFoundAsSuccess && response.StatusCode == System.Net.HttpStatusCode.NotFound)
                || (treatConflictAsSuccess && response.StatusCode == System.Net.HttpStatusCode.Conflict);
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
}
