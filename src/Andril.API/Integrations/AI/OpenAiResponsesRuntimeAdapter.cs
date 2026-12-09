using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Andril.AI.ChatBox;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.AI.Providers.OpenAi;
using Andril.AI.Recommendations;
using Microsoft.Extensions.Configuration;

namespace Andril.API.Integrations.AI;

/// <summary>
/// Config-gated OpenAI Responses dispatch boundary (<c>B05-T15</c>).
/// Only registered when <see cref="AiProviderReadinessInspector.Inspect"/> reports <c>Configured = true</c>.
/// </summary>
public sealed class OpenAiResponsesDispatchBoundary(
    IConfiguration configuration,
    IAiPrivacyNoticeGate privacyGate) : IAiProviderDispatchBoundary
{
    public async Task<AiProviderDispatchReceipt> DispatchAsync(
        AiProviderDispatchBinding binding,
        Func<CancellationToken, Task> invokeProvider,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(invokeProvider);

        // The generic callback is not a contextual attempt or withdrawal fence.
        if (binding.Actor.Module == AiModule.Social)
            return new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Denied);

        if (!AiProviderReadinessInspector.Inspect(configuration).Configured)
            return new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Unavailable);

        var gate = await privacyGate.EvaluateAsync(binding.Actor, cancellationToken);
        if (gate != AiPrivacyNoticeGateOutcome.Satisfied)
            return new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Denied);

        await invokeProvider(cancellationToken);
        return new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Sent);
    }

    public Task<AiProviderDispatchReceipt> DispatchContextualAsync(
        AiProviderDispatchBinding binding,
        AiConsentPendingReference pendingConsent,
        Func<CancellationToken, Task> invokeProvider,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(pendingConsent);
        ArgumentNullException.ThrowIfNull(invokeProvider);

        // The M1 HTTP transport remains reusable, but readiness and notice
        // acknowledgement alone are not a durable attempt/budget admission or
        // claim-to-send revocation fence. No external Social generation is
        // authorized by AND-M5-LEAD-AI-CTX-20261128-01.
        return Task.FromResult(new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Unavailable));
    }
}

/// <summary>
/// Config-gated OpenAI Responses provider for Learning AI (<c>B05-T15</c>).
/// Strictly enforces the 500-grapheme limit for both Free and Premium tiers and fails closed on invalid config.
/// </summary>
public sealed class OpenAiLearningResponseProvider(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration) : IAiResponseProvider
{
    private static readonly Uri Endpoint = new("https://api.openai.com/v1/responses");

    public async Task<AiProviderResponse> GenerateAsync(
        AiProviderPrompt prompt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(prompt);

        if (prompt.Module != AiModule.Learning)
            throw new UnauthorizedAccessException("Learning AI provider only serves the learning module.");

        if (string.IsNullOrWhiteSpace(prompt.Text) ||
            new StringInfo(prompt.Text).LengthInTextElements > AiPrototypeLimits.MaxUserTextElements)
        {
            throw new ArgumentException("AI input must contain between 1 and 500 Unicode text elements.", nameof(prompt));
        }

        var text = await InvokeOpenAiResponsesAsync(
            httpClientFactory,
            configuration,
            "You are ANDRIL Learning AI. Provide concise, accurate educational guidance.",
            prompt.Text,
            cancellationToken);

        return new AiProviderResponse(text, IsMock: false);
    }

    internal static async Task<string> InvokeOpenAiResponsesAsync(
        IHttpClientFactory factory,
        IConfiguration configuration,
        string instructions,
        string userInput,
        CancellationToken cancellationToken)
    {
        var report = AiProviderReadinessInspector.Inspect(configuration);
        if (!report.Configured)
            throw new InvalidOperationException(report.BlockingReason ?? "External AI provider is not configured.");

        var section = configuration.GetSection(AiExternalProviderOptions.SectionName);
        var apiKey = section["ApiKey"]!.Trim();
        var model = string.IsNullOrWhiteSpace(section["Model"])
            ? OpenAiResponsesRequestSerializer.ApprovedModel
            : section["Model"]!.Trim();

        var payload = JsonSerializer.Serialize(new
        {
            model,
            instructions,
            input = userInput,
            store = false
        });

        var client = factory.CreateClient(AiExternalProviderOptions.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("External AI provider request timed out.");
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new InvalidOperationException("External AI provider rate limit exceeded.");
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("External AI provider request failed.");

            JsonDocument doc;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("External AI provider returned malformed JSON.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException("External AI provider request timed out.");
            }

            using (doc)
            {
                var root = doc.RootElement;

                if (root.TryGetProperty("output_text", out var outputTextEl) &&
                    outputTextEl.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(outputTextEl.GetString()))
                {
                    return outputTextEl.GetString()!.Trim();
                }

                if (root.TryGetProperty("output", out var outputEl) && outputEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in outputEl.EnumerateArray())
                    {
                        if (!item.TryGetProperty("content", out var contentEl) || contentEl.ValueKind != JsonValueKind.Array)
                            continue;
                        foreach (var part in contentEl.EnumerateArray())
                        {
                            if (part.TryGetProperty("text", out var textEl) &&
                                textEl.ValueKind == JsonValueKind.String &&
                                !string.IsNullOrWhiteSpace(textEl.GetString()))
                            {
                                return textEl.GetString()!.Trim();
                            }
                        }
                    }
                }
            }
        }

        throw new InvalidOperationException("External AI provider returned an empty or unsupported response.");
    }
}

/// <summary>
/// Durable Social contextual AI dispatch boundary enforcing module isolation,
/// verified OpenAI provider configuration, privacy notice satisfaction, and live
/// consent continuation before invoking external OpenAI Responses transport.
/// </summary>
public sealed class SocialContextualAiDispatchBoundary(
    IConfiguration configuration,
    IAiPrivacyNoticeGate privacyGate,
    IAiContextualConsentRepository consentRepository) : IAiProviderDispatchBoundary
{
    public Task<AiProviderDispatchReceipt> DispatchAsync(
        AiProviderDispatchBinding binding,
        Func<CancellationToken, Task> invokeProvider,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(invokeProvider);
        return Task.FromResult(new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Denied));
    }

    public async Task<AiProviderDispatchReceipt> DispatchContextualAsync(
        AiProviderDispatchBinding binding,
        AiConsentPendingReference pendingConsent,
        Func<CancellationToken, Task> invokeProvider,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(pendingConsent);
        ArgumentNullException.ThrowIfNull(invokeProvider);

        if (binding.Actor.Module != AiModule.Social
            || pendingConsent.Reference.Operation.Actor != binding.Actor)
        {
            return new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Denied);
        }

        if (!AiProviderReadinessInspector.Inspect(configuration).Configured)
            return new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Unavailable);

        var gate = await privacyGate.EvaluateAsync(binding.Actor, cancellationToken);
        if (gate != AiPrivacyNoticeGateOutcome.Satisfied)
            return new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Denied);

        var lifecycle = await consentRepository.ReadLifecycleAsync(pendingConsent.Reference.Operation, cancellationToken);
        if (lifecycle is null)
            return new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Denied);

        var continuation = await consentRepository.CheckPendingAsync(pendingConsent, lifecycle, cancellationToken);
        if (continuation.Outcome != AiConsentOutcome.ContinuationVerified)
            return new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Denied);

        await invokeProvider(cancellationToken);
        return new AiProviderDispatchReceipt(AiProviderDispatchOutcome.Sent);
    }
}

/// <summary>
/// Config-gated OpenAI Responses generator for Social Contextual AI (<c>B05-T15</c>).
/// Dispatches only after consent &amp; privacy verification and never leaks PII or prompts.
/// </summary>
public sealed class OpenAiSocialContextualRecommendationGenerator(
    IAiProviderDispatchBoundary dispatchBoundary,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration) : IAiContextualRecommendationGenerator
{
    public Task<string> GenerateRecommendationAsync(
        AiModule module,
        AiAuthorizedActor actor,
        AiConsentPurpose purpose,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Admitted pending consent reference is required.");
    }

    public async Task<string> GenerateRecommendationAsync(
        AiModule module,
        AiAuthorizedActor actor,
        AiConsentPendingReference pendingConsent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(pendingConsent);
        cancellationToken.ThrowIfCancellationRequested();

        if (module != AiModule.Social)
            throw new UnauthorizedAccessException("Social contextual AI generator only serves the social module.");

        var binding = new AiProviderDispatchBinding(
            actor,
            pendingConsent.Reference.Operation.OperationId,
            new AiAcknowledgementRevision(pendingConsent.ConsentRevision, 1));

        string? generated = null;
        var receipt = await dispatchBoundary.DispatchContextualAsync(
            binding,
            pendingConsent,
            async ct =>
            {
                generated = await OpenAiLearningResponseProvider.InvokeOpenAiResponsesAsync(
                    httpClientFactory,
                    configuration,
                    "You are ANDRIL Social Contextual AI. Provide one brief, respectful, non-intrusive conversation suggestion.",
                    $"Generate a brief contextual suggestion for purpose {pendingConsent.Reference.Purpose.Id}.",
                    ct);
            },
            cancellationToken);

        if (receipt.Outcome != AiProviderDispatchOutcome.Sent || string.IsNullOrWhiteSpace(generated))
            throw new InvalidOperationException($"Social contextual AI dispatch is unavailable ({receipt.Outcome}).");

        return generated;
    }
}
