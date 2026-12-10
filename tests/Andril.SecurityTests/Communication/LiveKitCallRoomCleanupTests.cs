using Andril.API.Extensions;
using Andril.API.Integrations.RTC;
using Microsoft.Extensions.Configuration;
using System.Net;
using Xunit;

namespace Andril.SecurityTests.Communication;

public sealed class LiveKitCallRoomCleanupTests
{
    private sealed class ResponseHandler(HttpStatusCode statusCode, string body = "{}") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
    }

    private sealed class FixedClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{}", true)]
    [InlineData(HttpStatusCode.NotFound, "{\"code\":\"not_found\"}", true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}", false)]
    [InlineData(HttpStatusCode.Unauthorized, "{}", false)]
    public async Task TerminalCallCleanupReportsTheLiveKitProviderOutcome(
        HttpStatusCode statusCode,
        string responseBody,
        bool expected)
    {
        using var http = new HttpClient(new ResponseHandler(statusCode, responseBody));
        var liveKit = new LiveKitCallingClient(new FixedClientFactory(http), Config(enabled: true));

        var closed = await CommunicationChatRuntimeExtensions.TryCloseCallRoomAsync(
            liveKit, "andril-social-smoke", CancellationToken.None);

        Assert.Equal(expected, closed);
    }

    [Fact]
    public async Task TerminalCallCleanupFailsClosedWhenLiveKitIsDisabled()
    {
        var liveKit = new LiveKitCallingClient(new FixedClientFactory(
            new HttpClient(new ResponseHandler(HttpStatusCode.OK))), Config(enabled: false));

        var closed = await CommunicationChatRuntimeExtensions.TryCloseCallRoomAsync(
            liveKit, "andril-social-smoke", CancellationToken.None);

        Assert.False(closed);
    }

    private static IConfiguration Config(bool enabled) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Communication:LiveKit:Enabled"] = enabled.ToString(),
            ["Communication:LiveKit:ApiEndpoint"] = "https://livekit.test.invalid",
            ["Communication:LiveKit:RtcEndpoint"] = "wss://livekit.test.invalid",
            ["Communication:LiveKit:ApiKey"] = "test-api-key",
            ["Communication:LiveKit:ApiSecret"] = "test-only-secret-with-at-least-thirty-two-bytes"
        })
        .Build();
}
