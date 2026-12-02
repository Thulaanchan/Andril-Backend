using Andril.AI.Interfaces;
using Andril.AI.Providers.OpenAi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Andril.API.Integrations.AI;

/// <summary>
/// Server-only external AI provider transport configuration. Fails closed by default until
/// Ai:Provider:Enabled is true and a valid non-placeholder API key, approved model, and
/// bounded operation deadline are configured.
/// </summary>
public sealed class AiExternalProviderOptions
{
    public const string SectionName = "Ai:Provider";
    public const string HttpClientName = "OpenAiResponses";

    public bool Enabled { get; init; }
    public string Provider { get; init; } = "OpenAiResponses";
    public string ApiKey { get; init; } = string.Empty;
    public string Model { get; init; } = OpenAiResponsesRequestSerializer.ApprovedModel;
    public int OperationTimeoutSeconds { get; init; } = 30;
    public bool LearningAiEnabled { get; init; }
    public bool SocialContextualAiEnabled { get; init; }

    public override string ToString() => "AiExternalProviderOptions [credentials omitted]";
}

public sealed record AiProviderReadinessReport(
    bool Enabled,
    bool Configured,
    bool LearningRuntimeEnabled,
    bool SocialContextualRuntimeEnabled,
    string Provider,
    string ReadinessState,
    string? BlockingReason);

public static class AiProviderReadinessInspector
{
    public static AiProviderReadinessReport Inspect(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(AiExternalProviderOptions.SectionName);
        var provider = string.IsNullOrWhiteSpace(section["Provider"])
            ? "OpenAiResponses"
            : section["Provider"]!.Trim();
        var learningEnabled = configuration.GetValue<bool>("Learning:AiRuntime:Enabled");
        var socialEnabled = configuration.GetValue<bool>("Social:ContextualAi:Enabled");
        var enabled = section.GetValue<bool>("Enabled");

        if (!enabled)
        {
            return new AiProviderReadinessReport(
                Enabled: false,
                Configured: false,
                LearningRuntimeEnabled: learningEnabled,
                SocialContextualRuntimeEnabled: socialEnabled,
                Provider: provider,
                ReadinessState: "fail_closed_disabled",
                BlockingReason: "External AI provider transport is disabled by configuration.");
        }

        if (!string.Equals(provider, "OpenAiResponses", StringComparison.Ordinal))
        {
            return Blocked(
                provider,
                learningEnabled,
                socialEnabled,
                "Only the OpenAiResponses external provider contract is supported.");
        }

        var model = section["Model"];
        if (string.IsNullOrWhiteSpace(model))
        {
            model = OpenAiResponsesRequestSerializer.ApprovedModel;
        }

        if (!string.Equals(model.Trim(), OpenAiResponsesRequestSerializer.ApprovedModel, StringComparison.Ordinal))
        {
            return Blocked(
                provider,
                learningEnabled,
                socialEnabled,
                "Configured external AI model does not match the approved OpenAI Responses model.");
        }

        var apiKey = section["ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey) || !IsValidBearerCredential(apiKey.Trim()))
        {
            return Blocked(
                provider,
                learningEnabled,
                socialEnabled,
                "External AI provider ApiKey is missing, invalid, or uses an unapproved placeholder.");
        }

        var timeoutSeconds = section.GetValue<int?>("OperationTimeoutSeconds") ?? 30;
        if (timeoutSeconds is < 1 or > 120)
        {
            return Blocked(
                provider,
                learningEnabled,
                socialEnabled,
                "External AI provider OperationTimeoutSeconds must be between 1 and 120.");
        }

        return new AiProviderReadinessReport(
            Enabled: true,
            Configured: true,
            LearningRuntimeEnabled: learningEnabled,
            SocialContextualRuntimeEnabled: socialEnabled,
            Provider: provider,
            ReadinessState: "ready_configured",
            BlockingReason: null);
    }

    /// <summary>
    /// Registers the hardened <see cref="HttpClient"/> pipeline for OpenAI Responses ONLY when
    /// <c>Ai:Provider:Enabled = true</c> and configuration passes fail-closed validation.
    /// Does not register any permissive <see cref="IAiProviderDispatchBoundary"/> or bypass
    /// <see cref="IAiPrivacyNoticeGate"/>.
    /// </summary>
    public static IServiceCollection AddVerifiedAiProviderHttpClient(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var report = Inspect(configuration);
        if (!report.Configured)
        {
            return services;
        }

        var timeoutSeconds = configuration.GetValue<int?>("Ai:Provider:OperationTimeoutSeconds") ?? 30;
        services.AddHttpClient(AiExternalProviderOptions.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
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

        return services;
    }

    private static AiProviderReadinessReport Blocked(
        string provider,
        bool learningEnabled,
        bool socialEnabled,
        string reason) =>
        new(
            Enabled: true,
            Configured: false,
            LearningRuntimeEnabled: learningEnabled,
            SocialContextualRuntimeEnabled: socialEnabled,
            Provider: provider,
            ReadinessState: "blocked_invalid_configuration",
            BlockingReason: reason);

    private static bool IsValidBearerCredential(string value)
    {
        if (value.Length < 12
            || value.Contains("replace", StringComparison.OrdinalIgnoreCase)
            || value.Contains("placeholder", StringComparison.OrdinalIgnoreCase)
            || value.Contains("changeme", StringComparison.OrdinalIgnoreCase)
            || value.Equals("test-key", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return value.All(static c =>
            char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/' or '=');
    }
}
