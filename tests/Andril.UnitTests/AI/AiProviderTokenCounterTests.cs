using Andril.AI.ChatBox;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.AI.Providers.OpenAi;
using System.Net;
using System.Text;
using Xunit;

namespace Andril.UnitTests.AI;

/// <summary>Verifies aggregate input-token evidence with a synthetic HTTP handler only. No test
/// makes a live provider call or treats aggregate counts as budget settlement evidence.</summary>
public sealed class AiProviderTokenCounterTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static AiTokenCountRequest Request(string model = OpenAiResponsesRequestSerializer.ApprovedModel,
        string framing = OpenAiResponsesRequestSerializer.SerializationRevision, string text = "Private தமிழ் සිංහල") =>
        new(model, framing, "Private system", [], text);
    private static AiPreparedProviderPayload Payload(AiTokenCountRequest r) =>
        OpenAiResponsesRequestSerializer.Prepare(r, AiTextResponseProvider.Candidate(r)).MeasurementPayload;

    [Theory]
    [InlineData("English")]
    [InlineData("தமிழ்")]
    [InlineData("සිංහල")]
    [InlineData("Tanglish mixed தமிழ் 👩🏽‍💻")]
    public async Task PinnedExactPayloadReturnsUnavailableNotInventedNumbers(string text)
    {
        var request = Request(text: text); var payload = Payload(request);
        var before = payload.CopyUtf8Payload();
        var result = await new AiProviderTokenCounter().CountAsync(request, payload);
        Assert.Equal(AiTokenCountState.Unavailable, result.State);
        Assert.Null(result.Evidence); Assert.Null(result.Provenance); Assert.Null(result.PayloadBinding);
        Assert.Equal(before, payload.CopyUtf8Payload());
        Assert.DoesNotContain(text, result.ToString());
        Assert.NotEqual(AiTokenCountValidationOutcome.ValidMeasurement, AiTokenCountContract.Validate(request, result, payload));
    }

    [Theory]
    [InlineData("model", AiTokenCountState.UnsupportedModel)]
    [InlineData("framing", AiTokenCountState.UnsupportedConfiguration)]
    [InlineData("configuration", AiTokenCountState.UnsupportedConfiguration)]
    [InlineData("stale", AiTokenCountState.Unreliable)]
    [InlineData("bytes", AiTokenCountState.Unreliable)]
    [InlineData("generic", AiTokenCountState.Unreliable)]
    public async Task UnsupportedOrInconsistentInputFailsClosed(string defect, AiTokenCountState expected)
    {
        var request = Request(); var payload = Payload(request);
        switch (defect)
        {
            case "model": request = Request(model: "unapproved-model"); break;
            case "framing": request = Request(framing: "stale-framing"); break;
            case "configuration": payload = new(request, payload.CopyUtf8Payload(), "unapproved-config"); break;
            case "stale": request = Request(text: "different private current"); break;
            case "bytes":
                var bytes = payload.CopyUtf8Payload(); bytes[0] ^= 1;
                payload = new(request, bytes, payload.Binding.ExecutionConfiguration); break;
            default: payload = new(request, "{}"u8, payload.Binding.ExecutionConfiguration); break;
        }
        var result = await new AiProviderTokenCounter().CountAsync(request, payload);
        Assert.Equal(expected, result.State);
        Assert.Null(result.Evidence); Assert.Null(result.Provenance); Assert.Null(result.PayloadBinding);
    }

    [Fact]
    public async Task CancellationAndMissingInputAreRejected()
    {
        var r = Request(); var p = Payload(r); var counter = new AiProviderTokenCounter();
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => counter.CountAsync(r, p, cts.Token));
        await Assert.ThrowsAsync<ArgumentNullException>(() => counter.CountAsync(null!, p));
        await Assert.ThrowsAsync<ArgumentNullException>(() => counter.CountAsync(r, null!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AiTokenCountContract.CountVerifiedAsync(counter, r, p));
    }

    [Fact]
    public async Task InputTokensEndpointReturnsBoundAggregateWithoutInventingBreakdown()
    {
        var request = Request();
        var payload = Payload(request);
        var original = payload.CopyUtf8Payload();
        var calls = 0;
        using var client = new HttpClient(new Handler(async (message, token) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.Equal("https://api.openai.com/v1/responses/input_tokens", message.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", message.Headers.Authorization?.Scheme);
            Assert.Equal("synthetic-test-token", message.Headers.Authorization?.Parameter);
            Assert.Equal(original, await message.Content!.ReadAsByteArrayAsync(token));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"object\":\"response.input_tokens\",\"input_tokens\":37}",
                    Encoding.UTF8, "application/json"),
                RequestMessage = message
            };
            return response;
        }));
        var transport = new OpenAiResponsesInputTokensTransport(client, Deadline);
        var credential = new OpenAiTransportCredential("synthetic-test-token");

        var result = await transport.CountAsync(request, payload, credential);

        Assert.Equal(1, calls);
        Assert.Equal(OpenAiInputTokenCountOutcome.Counted, result.Outcome);
        Assert.Equal(37, result.InputTokens);
        Assert.False(AiBudgetPolicy.ValidTokens(null, request.Model));
        Assert.Equal(original, payload.CopyUtf8Payload());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"object\":\"response.input_tokens\",\"input_tokens\":0}")]
    [InlineData("{\"object\":\"wrong\",\"input_tokens\":37}")]
    [InlineData("{\"object\":\"response.input_tokens\",\"input_tokens\":37,\"extra\":true}")]
    [InlineData("not-json")]
    public async Task InvalidSyntheticCountResponsesFailClosed(string body)
    {
        var request = Request();
        var payload = Payload(request);
        using var client = new HttpClient(new Handler((message, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
            RequestMessage = message
        })));
        var transport = new OpenAiResponsesInputTokensTransport(client, Deadline);

        var result = await transport.CountAsync(request, payload,
            new OpenAiTransportCredential("synthetic-test-token"));

        Assert.Equal(OpenAiInputTokenCountOutcome.InvalidResponse, result.Outcome);
        Assert.Null(result.InputTokens);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
