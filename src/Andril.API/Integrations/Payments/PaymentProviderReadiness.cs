using Andril.Persistence.Repositories.Economy;

namespace Andril.API.Integrations.Payments;

public sealed class PaymentProviderOptions
{
    public const string SectionName = "Payments:Providers";

    public StripeProviderOptions Stripe { get; init; } = new();
    public AppleAppStoreProviderOptions AppleAppStore { get; init; } = new();
    public GooglePlayProviderOptions GooglePlay { get; init; } = new();

    public override string ToString() =>
        $"PaymentProviderOptions(StripeConfigured={Stripe.IsConfigured()}, AppleConfigured={AppleAppStore.IsConfigured()}, GoogleConfigured={GooglePlay.IsConfigured()})";
}

public sealed class StripeProviderOptions
{
    public bool Enabled { get; init; }
    public string WebhookSigningSecret { get; init; } = string.Empty;
    public string ApiKey { get; init; } = string.Empty;

    public bool IsConfigured() =>
        Enabled
        && !string.IsNullOrWhiteSpace(WebhookSigningSecret)
        && !string.IsNullOrWhiteSpace(ApiKey);

    public override string ToString() => $"StripeProviderOptions(Enabled={Enabled}, Configured={IsConfigured()})";
}

public sealed class AppleAppStoreProviderOptions
{
    public bool Enabled { get; init; }
    public string IssuerId { get; init; } = string.Empty;
    public string KeyId { get; init; } = string.Empty;
    public string BundleId { get; init; } = string.Empty;
    public string SigningKeyPem { get; init; } = string.Empty;

    public bool IsConfigured() =>
        Enabled
        && !string.IsNullOrWhiteSpace(IssuerId)
        && !string.IsNullOrWhiteSpace(KeyId)
        && !string.IsNullOrWhiteSpace(BundleId)
        && !string.IsNullOrWhiteSpace(SigningKeyPem);

    public override string ToString() => $"AppleAppStoreProviderOptions(Enabled={Enabled}, Configured={IsConfigured()})";
}

public sealed class GooglePlayProviderOptions
{
    public bool Enabled { get; init; }
    public string PackageName { get; init; } = string.Empty;
    public string ServiceAccountJson { get; init; } = string.Empty;
    public string PubSubVerificationAudience { get; init; } = string.Empty;

    public bool IsConfigured() =>
        Enabled
        && !string.IsNullOrWhiteSpace(PackageName)
        && !string.IsNullOrWhiteSpace(ServiceAccountJson)
        && !string.IsNullOrWhiteSpace(PubSubVerificationAudience);

    public override string ToString() => $"GooglePlayProviderOptions(Enabled={Enabled}, Configured={IsConfigured()})";
}

public sealed record PaymentProviderStatus(
    string Provider,
    bool Enabled,
    bool CredentialsConfigured,
    string ReadinessState,
    string BlockingReason);

public sealed record PaymentProviderReadinessReport(
    bool AnyProviderReady,
    IReadOnlyList<PaymentProviderStatus> Providers);

public static class PaymentProviderReadinessInspector
{
    public static PaymentProviderReadinessReport Inspect(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = new PaymentProviderOptions();
        configuration.GetSection(PaymentProviderOptions.SectionName).Bind(options);

        var stripe = new PaymentProviderStatus(
            "stripe",
            options.Stripe.Enabled,
            options.Stripe.IsConfigured(),
            options.Stripe.IsConfigured() ? "credentials_present_adapter_required" : "fail_closed_unconfigured",
            options.Stripe.IsConfigured() ? "live_psp_verification_adapter_pending" : "missing_stripe_credentials");

        var apple = new PaymentProviderStatus(
            "apple_app_store",
            options.AppleAppStore.Enabled,
            options.AppleAppStore.IsConfigured(),
            options.AppleAppStore.IsConfigured() ? "credentials_present_adapter_required" : "fail_closed_unconfigured",
            options.AppleAppStore.IsConfigured() ? "live_storekit_verification_adapter_pending" : "missing_apple_storekit_credentials");

        var google = new PaymentProviderStatus(
            "google_play",
            options.GooglePlay.Enabled,
            options.GooglePlay.IsConfigured(),
            options.GooglePlay.IsConfigured() ? "credentials_present_adapter_required" : "fail_closed_unconfigured",
            options.GooglePlay.IsConfigured() ? "live_google_play_verification_adapter_pending" : "missing_google_play_credentials");

        PaymentProviderStatus[] list = [stripe, apple, google];
        return new(list.Any(x => x.CredentialsConfigured), list);
    }
}

internal interface IPhase04NamedPaymentAdapter
{
    string Provider { get; }
    Task<VerifiedPaymentEvent> VerifyAsync(string opaqueEvidence, CancellationToken token);
}

internal sealed class ConfiguredPhase04PaymentRouter : IPhase04PaymentAdapter
{
    private readonly IReadOnlyDictionary<string, IPhase04NamedPaymentAdapter> _adapters;
    private readonly string _provider;

    public ConfiguredPhase04PaymentRouter(
        IEnumerable<IPhase04NamedPaymentAdapter> adapters,
        IConfiguration configuration)
    {
        _adapters = adapters
            .Where(a => !string.IsNullOrWhiteSpace(a.Provider))
            .ToDictionary(a => a.Provider.Trim().ToLowerInvariant(), StringComparer.Ordinal);

        var report = PaymentProviderReadinessInspector.Inspect(configuration);
        var active = report.Providers.FirstOrDefault(p => p.CredentialsConfigured && _adapters.ContainsKey(p.Provider));
        _provider = active?.Provider ?? "unconfigured";
    }

    public string Provider => _provider;

    public Task<VerifiedPaymentEvent> VerifyAsync(string opaqueEvidence, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.Equals(_provider, "unconfigured", StringComparison.Ordinal)
            || !_adapters.TryGetValue(_provider, out var adapter))
        {
            throw new FinancialContractException("psp_provider_contract");
        }

        return adapter.VerifyAsync(opaqueEvidence, token);
    }
}
