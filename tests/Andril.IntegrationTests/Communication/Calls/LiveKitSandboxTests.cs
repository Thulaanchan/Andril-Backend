using Andril.API.Development.Calls;
using Andril.API.Integrations.RTC;
using Andril.Communication.Calls.Development;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Andril.IntegrationTests.Communication.Calls;

public sealed class LiveKitSandboxFactAttribute : FactAttribute
{
    public LiveKitSandboxFactAttribute()
    {
        if (System.Environment.GetEnvironmentVariable("ANDRIL_RUN_LIVEKIT_SANDBOX") != "true")
            Skip = "Actual LiveKit sandbox connection NOT EXECUTED; explicit opt-in required.";
    }
}
public sealed class LiveKitSandboxTests
{
    private sealed class SandboxEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "ChatRealtimeDevelopment";
        public string ApplicationName { get; set; } = "D12Sandbox";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
    [LiveKitSandboxFact]
    public async Task D12ActualSandboxRoomTokensInspectionAndCleanup()
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables("ANDRIL_").Build();
        var environment = new SandboxEnvironment();
        var options = LiveKitSandboxConfiguration.Load(configuration, environment);
        using var client = LiveKitSandboxConfiguration.CreateClient();
        var adapter = new LiveKitDevelopmentAdapter(client, options, environment);
        var room = new CallProviderReference("cr_" + Guid.NewGuid().ToString("N"),
            "cp_" + Guid.NewGuid().ToString("N"), "cp_" + Guid.NewGuid().ToString("N"));
        var operationFailed = false;
        try
        {
            await adapter.CreateOrGetRoomAsync(room, default);
            Assert.True((await adapter.InspectAsync(room, default)).RoomExists);
            var caller = await adapter.IssueCredentialAsync(room, room.CallerIdentity, CallType.Audio, TimeSpan.FromMinutes(1), default);
            var callee = await adapter.IssueCredentialAsync(room, room.CalleeIdentity, CallType.Audio, TimeSpan.FromMinutes(1), default);
            Assert.NotEqual(caller.Token, callee.Token);
            Assert.Equal(room.CallerIdentity, caller.Identity);
            Assert.Equal(room.CalleeIdentity, callee.Identity);
            await VerifyProductionBackendClientAsync(configuration);
            await VerifyUnauthorizedRoomCreationDeniedAsync(configuration);
            await VerifyStreamingControlPlaneAsync(configuration);
        }
        catch
        {
            operationFailed = true;
            throw;
        }
        finally
        {
            // Also attempted after an uncertain CreateRoom acknowledgement. Never enumerate/delete unrelated rooms.
            try
            {
                try
                {
                    try { await adapter.RemoveParticipantAsync(room, room.CallerIdentity, default); }
                    finally { await adapter.RemoveParticipantAsync(room, room.CalleeIdentity, default); }
                }
                finally { await adapter.CloseRoomAsync(room, default); }
            }
            catch when (operationFailed) { }
        }
        Assert.False((await adapter.InspectAsync(room, default)).RoomExists);
    }

    private static async Task VerifyProductionBackendClientAsync(IConfiguration configuration)
    {
        // Exercise the production Twirp client with the same authorized sandbox configuration.
        // Tokens and provider credentials are intentionally never written to test output.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(configuration);
        LiveKitCallingClient.AddHttpClient(services, configuration);
        services.AddScoped<LiveKitCallingClient>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var backendClient = scope.ServiceProvider.GetRequiredService<LiveKitCallingClient>();
        Assert.True(backendClient.IsConfigured);

        var roomName = "andril-backend-smoke-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.True(await backendClient.CreateOrGetRoomAsync(roomName));
            var caller = backendClient.IssueParticipantToken(roomName, "caller-" + Guid.NewGuid().ToString("N"), "video");
            var callee = backendClient.IssueParticipantToken(roomName, "callee-" + Guid.NewGuid().ToString("N"), "audio");
            Assert.NotEqual(caller.Token, callee.Token);
            Assert.Equal(roomName, caller.RoomName);
            Assert.Equal(roomName, callee.RoomName);
            Assert.Equal(new Uri(configuration["LiveKitSandbox:RtcEndpoint"]!, UriKind.Absolute), caller.RtcEndpoint);
            Assert.StartsWith("caller-", caller.Identity, StringComparison.Ordinal);
            Assert.StartsWith("callee-", callee.Identity, StringComparison.Ordinal);
        }
        finally
        {
            Assert.True(await backendClient.CloseRoomAsync(roomName));
        }
    }

    private static async Task VerifyUnauthorizedRoomCreationDeniedAsync(IConfiguration configuration)
    {
        var apiEndpoint = configuration["LiveKitSandbox:ApiEndpoint"]!;
        var apiKey = configuration["LiveKitSandbox:ApiKey"]!;
        var apiSecret = configuration["LiveKitSandbox:ApiSecret"]!;
        var roomName = "andril-unauthorized-smoke-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(apiEndpoint.TrimEnd('/') + "/twirp/livekit.RoomService/CreateRoom"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            MintServerToken(apiKey, apiSecret, now, new { roomCreate = false, roomAdmin = false }));
        request.Content = JsonContent.Create(new { name = roomName, empty_timeout = 60, max_participants = 1 });
        using var response = await client.SendAsync(request);

        if (response.IsSuccessStatusCode)
        {
            using var cleanup = new HttpRequestMessage(HttpMethod.Post,
                new Uri(apiEndpoint.TrimEnd('/') + "/twirp/livekit.RoomService/DeleteRoom"));
            cleanup.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                MintServerToken(apiKey, apiSecret, now, new { roomCreate = true, roomAdmin = true, room = roomName }));
            cleanup.Content = JsonContent.Create(new { room = roomName });
            using var cleanupResponse = await client.SendAsync(cleanup);
            Assert.True(cleanupResponse.IsSuccessStatusCode, "Unexpectedly authorized room creation could not be cleaned up.");
        }

        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Expected provider denial for a token without room-management grants; received HTTP {(int)response.StatusCode}.");
    }

    private static string MintServerToken(string apiKey, string apiSecret, DateTimeOffset now, object videoGrant)
    {
        var claims = new[]
        {
            new Claim("iat", now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ClaimValueTypes.Integer64),
            new Claim("video", JsonSerializer.Serialize(videoGrant), JsonClaimValueTypes.Json)
        };
        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(apiSecret));
        var credentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(apiKey, null, claims, now.AddSeconds(-1).UtcDateTime,
            now.AddSeconds(30).UtcDateTime, credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task VerifyStreamingControlPlaneAsync(IConfiguration configuration)
    {
        var streamingConfiguration = new ConfigurationBuilder()
            .AddConfiguration(configuration)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Communication:LiveStreaming:Enabled"] = "true",
                ["Communication:LiveStreaming:MaximumDurationSeconds"] = "3600",
                ["Communication:LiveStreaming:MaximumParticipants"] = "3"
            })
            .Build();
        var roomName = "andril-stream-smoke-" + Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(streamingConfiguration);
        LiveKitCallingClient.AddHttpClient(services, streamingConfiguration);
        services.AddScoped<LiveKitCallingClient>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var liveKit = scope.ServiceProvider.GetRequiredService<LiveKitCallingClient>();

        Assert.True(await liveKit.CreateOrGetStreamingRoomAsync(roomName, 3));
        try
        {
            using var listed = await ListRoomsAsync(streamingConfiguration, roomName);
            Assert.Contains(listed.RootElement.GetProperty("rooms").EnumerateArray(),
                item => item.GetProperty("name").GetString() == roomName);

            var issuer = new LiveKitStreamingTokenIssuer(streamingConfiguration);
            var host = issuer.IssueHostToken(roomName, Guid.NewGuid());
            var viewer = issuer.IssueViewerToken(roomName, Guid.NewGuid());
            using var hostPayload = DecodeTokenPayload(host.Token);
            using var viewerPayload = DecodeTokenPayload(viewer.Token);
            var hostGrant = hostPayload.RootElement.GetProperty("video");
            var viewerGrant = viewerPayload.RootElement.GetProperty("video");
            Assert.Equal(roomName, hostGrant.GetProperty("room").GetString());
            Assert.Equal(roomName, viewerGrant.GetProperty("room").GetString());
            Assert.True(hostGrant.GetProperty("roomJoin").GetBoolean());
            Assert.True(hostGrant.GetProperty("canPublish").GetBoolean());
            Assert.True(hostGrant.GetProperty("canSubscribe").GetBoolean());
            Assert.False(hostGrant.GetProperty("roomAdmin").GetBoolean());
            Assert.False(hostGrant.GetProperty("roomCreate").GetBoolean());
            Assert.True(viewerGrant.GetProperty("roomJoin").GetBoolean());
            Assert.False(viewerGrant.GetProperty("canPublish").GetBoolean());
            Assert.True(viewerGrant.GetProperty("canSubscribe").GetBoolean());
            Assert.False(viewerGrant.GetProperty("roomAdmin").GetBoolean());
            Assert.False(viewerGrant.GetProperty("roomCreate").GetBoolean());
        }
        finally
        {
            Assert.True(await liveKit.CloseRoomAsync(roomName), "LiveKit stream smoke room cleanup failed.");
        }

        using var afterCleanup = await ListRoomsAsync(streamingConfiguration, roomName);
        Assert.Empty(afterCleanup.RootElement.GetProperty("rooms").EnumerateArray());
    }

    private static async Task<JsonDocument> ListRoomsAsync(IConfiguration configuration, string roomName)
    {
        var now = DateTimeOffset.UtcNow;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(configuration["LiveKitSandbox:ApiEndpoint"]!.TrimEnd('/') + "/twirp/livekit.RoomService/ListRooms"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            MintServerToken(configuration["LiveKitSandbox:ApiKey"]!, configuration["LiveKitSandbox:ApiSecret"]!,
                now, new { roomList = true }));
        request.Content = JsonContent.Create(new { names = new[] { roomName } });
        using var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode,
            $"LiveKit room inspection failed with HTTP {(int)response.StatusCode}.");
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
    }

    private static JsonDocument DecodeTokenPayload(string token)
    {
        var segments = token.Split('.');
        Assert.Equal(3, segments.Length);
        var payload = segments[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + ((4 - payload.Length % 4) % 4), '=');
        return JsonDocument.Parse(Convert.FromBase64String(payload));
    }
}
