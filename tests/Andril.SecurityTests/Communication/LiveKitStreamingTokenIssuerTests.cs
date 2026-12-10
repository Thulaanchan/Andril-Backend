using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Andril.API.Integrations.RTC;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Andril.SecurityTests.Communication;

public sealed class LiveKitStreamingTokenIssuerTests
{
    [Fact]
    public void HostAndViewerTokensAreRoomBoundShortLivedAndHaveDistinctMediaGrants()
    {
        var config = Config(enabled: true);
        var issuer = new LiveKitStreamingTokenIssuer(config);
        var host = issuer.IssueHostToken("stream_123", Guid.NewGuid());
        var viewer = issuer.IssueViewerToken("stream_123", Guid.NewGuid());

        var hostGrant = Grant(host.Token);
        var viewerGrant = Grant(viewer.Token);
        AssertValidSignature(host.Token, config["Communication:LiveKit:ApiSecret"]!);
        Assert.Equal("stream_123", hostGrant.GetProperty("room").GetString());
        Assert.True(hostGrant.GetProperty("canPublish").GetBoolean());
        Assert.True(hostGrant.GetProperty("canSubscribe").GetBoolean());
        Assert.False(hostGrant.GetProperty("roomAdmin").GetBoolean());
        Assert.False(viewerGrant.GetProperty("canPublish").GetBoolean());
        Assert.True(viewerGrant.GetProperty("canSubscribe").GetBoolean());
        Assert.False(viewerGrant.TryGetProperty("canPublishSources", out _));
        Assert.False(viewerGrant.GetProperty("roomAdmin").GetBoolean());
        Assert.InRange(host.ExpiresAtUtc - DateTimeOffset.UtcNow, TimeSpan.Zero, TimeSpan.FromMinutes(5));
        Assert.DoesNotContain(config["Communication:LiveKit:ApiSecret"]!, host.Token, StringComparison.Ordinal);
    }

    [Fact]
    public void TokenIssuanceFailsClosedWithoutProviderConfigurationAndRejectsInvalidRoomNames()
    {
        var issuer = new LiveKitStreamingTokenIssuer(Config(enabled: false));
        Assert.Throws<InvalidOperationException>(() => issuer.IssueHostToken("stream_123", Guid.NewGuid()));
        Assert.Throws<InvalidOperationException>(() => new LiveKitStreamingTokenIssuer(
            Config(enabled: true, streamingEnabled: false)).IssueHostToken("stream_123", Guid.NewGuid()));
        var noDuration = new ConfigurationBuilder()
            .AddConfiguration(Config(enabled: true))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Communication:LiveStreaming:MaximumDurationSeconds"] = "0"
            }).Build();
        Assert.Throws<InvalidOperationException>(() => new LiveKitStreamingTokenIssuer(noDuration)
            .IssueHostToken("stream_123", Guid.NewGuid()));
        var configured = new LiveKitStreamingTokenIssuer(Config(enabled: true));
        Assert.Throws<ArgumentException>(() => configured.IssueViewerToken("../private", Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => configured.IssueHostToken("stream_123", Guid.Empty));
    }

    private static JsonElement Grant(string token)
    {
        var payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
        return doc.RootElement.GetProperty("video").Clone();
    }

    private static void AssertValidSignature(string token, string secret)
    {
        var parts = token.Split('.');
        Assert.Equal(3, parts.Length);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var expected = hmac.ComputeHash(Encoding.UTF8.GetBytes(parts[0] + "." + parts[1]));
        var actualPart = parts[2].Replace('-', '+').Replace('_', '/');
        actualPart = actualPart.PadRight(actualPart.Length + (4 - actualPart.Length % 4) % 4, '=');
        Assert.True(CryptographicOperations.FixedTimeEquals(expected, Convert.FromBase64String(actualPart)));
    }

    private static IConfiguration Config(bool enabled, bool streamingEnabled = true) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Communication:LiveKit:Enabled"] = enabled.ToString().ToLowerInvariant(),
            ["Communication:LiveKit:ApiEndpoint"] = "https://livekit.example.test/",
            ["Communication:LiveKit:RtcEndpoint"] = "wss://livekit.example.test/",
            ["Communication:LiveKit:ApiKey"] = "ANDRIL_TEST_KEY",
            ["Communication:LiveKit:ApiSecret"] = new string('s', 48),
            ["Communication:LiveKit:ServerTokenLifetimeSeconds"] = "120",
            ["Communication:LiveStreaming:Enabled"] = streamingEnabled.ToString().ToLowerInvariant(),
            ["Communication:LiveStreaming:MaximumDurationSeconds"] = "3600",
            ["Communication:LiveStreaming:MaximumParticipants"] = "20"
        }).Build();
}
