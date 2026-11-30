using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Andril.AI.Interfaces;

namespace Andril.AI.Providers.OpenAi;

internal enum OpenAiInputTokenCountOutcome { Counted, Unavailable, InvalidRequest, InvalidResponse }

internal sealed record OpenAiInputTokenCountResult(OpenAiInputTokenCountOutcome Outcome, int? InputTokens = null)
{
    public override string ToString() => $"OpenAI input token count: {Outcome}";
}

/// <summary>
/// Isolated input-token endpoint adapter. It is not registered and cannot create an HttpClient or
/// obtain credentials. Tests inject a synthetic credential and mock handler. A future caller must
/// independently authorize external prompt disclosure and preserve the exact prepared payload.
/// </summary>
internal sealed class OpenAiResponsesInputTokensTransport
{
    private static readonly Uri Destination = new("https://api.openai.com/v1/responses/input_tokens");
    private const int MaxResponseBytes = 1024;
    private readonly HttpClient _http;
    private readonly TimeSpan _operationTimeout;
    private readonly TimeProvider _clock;

    internal OpenAiResponsesInputTokensTransport(HttpClient http, TimeSpan operationTimeout,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (operationTimeout <= TimeSpan.Zero || operationTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(operationTimeout));
        _http = http;
        _operationTimeout = operationTimeout;
        _clock = clock ?? TimeProvider.System;
    }

    internal async Task<OpenAiInputTokenCountResult> CountAsync(AiTokenCountRequest? request,
        AiPreparedProviderPayload? payload, OpenAiTransportCredential? credential,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);
        if (request is null || payload is null || credential is null || _http.DefaultRequestHeaders.Any() ||
            request.Model != OpenAiResponsesRequestSerializer.ApprovedModel ||
            request.FramingRevision != OpenAiResponsesRequestSerializer.SerializationRevision ||
            payload.Binding.ExecutionConfiguration != OpenAiResponsesRequestSerializer.ExecutionConfiguration ||
            !payload.MatchesRequest(request))
            return new(OpenAiInputTokenCountOutcome.InvalidRequest);

        byte[] bytes;
        try
        {
            var expected = OpenAiResponsesRequestSerializer.Prepare(request,
                AiTextResponseProvider.Candidate(request));
            bytes = payload.CopyUtf8Payload();
            if (!expected.MatchesPayload(bytes) || expected.MeasurementPayload.Binding != payload.Binding)
                return new(OpenAiInputTokenCountOutcome.InvalidRequest);
        }
        catch (InvalidOperationException) { return new(OpenAiInputTokenCountOutcome.InvalidRequest); }

        using var deadline = new CancellationTokenSource(_operationTimeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, Destination)
            {
                Content = new ByteArrayContent(bytes)
            };
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            credential.Attach(message);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead,
                linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            if (response.StatusCode != System.Net.HttpStatusCode.OK ||
                response.RequestMessage?.RequestUri != Destination)
                return new(OpenAiInputTokenCountOutcome.Unavailable);

            var content = response.Content;
            var type = content.Headers.ContentType;
            if (!string.Equals(type?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                (type?.CharSet is { } charset && !charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase)) ||
                content.Headers.ContentEncoding.Any() || content.Headers.ContentLength > MaxResponseBytes)
                return new(OpenAiInputTokenCountOutcome.InvalidResponse);

            await using var stream = await content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            var body = new byte[MaxResponseBytes + 1];
            var length = 0;
            while (length < body.Length)
            {
                linked.Token.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(body.AsMemory(length, body.Length - length), linked.Token)
                    .ConfigureAwait(false);
                if (read == 0) break;
                length += read;
            }
            if (length == 0 || length > MaxResponseBytes ||
                content.Headers.ContentLength is { } declared && declared != length)
                return new(OpenAiInputTokenCountOutcome.InvalidResponse);

            using var json = JsonDocument.Parse(new ReadOnlyMemory<byte>(body, 0, length));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("object", out var kind) || kind.ValueKind != JsonValueKind.String ||
                kind.GetString() != "response.input_tokens" ||
                !root.TryGetProperty("input_tokens", out var count) ||
                count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var tokens) || tokens <= 0 ||
                root.EnumerateObject().Count() != 2)
                return new(OpenAiInputTokenCountOutcome.InvalidResponse);
            linked.Token.ThrowIfCancellationRequested();
            return new(OpenAiInputTokenCountOutcome.Counted, tokens);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new(OpenAiInputTokenCountOutcome.Unavailable); }
        catch (HttpRequestException) { return new(OpenAiInputTokenCountOutcome.Unavailable); }
        catch (IOException) { return new(OpenAiInputTokenCountOutcome.Unavailable); }
        catch (DecoderFallbackException) { return new(OpenAiInputTokenCountOutcome.InvalidResponse); }
        catch (JsonException) { return new(OpenAiInputTokenCountOutcome.InvalidResponse); }
        catch (ObjectDisposedException) { return new(OpenAiInputTokenCountOutcome.Unavailable); }
        catch (InvalidOperationException) { return new(OpenAiInputTokenCountOutcome.Unavailable); }
    }
}
