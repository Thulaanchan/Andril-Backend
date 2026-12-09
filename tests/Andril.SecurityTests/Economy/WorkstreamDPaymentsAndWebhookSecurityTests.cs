using System.Net;
using System.Text;
using Andril.API.Extensions;
using Andril.API.Integrations.Payments;
using Andril.Economy.Payments;
using Andril.Persistence.Repositories.Economy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Economy;

public sealed class WorkstreamDPaymentsAndWebhookSecurityTests
{
    [Fact]
    public void PaymentProviderReadinessInspector_MarksStripeReadyOnlyWhenConfiguredAndKeepsAppleGoogleFailClosed()
    {
        var emptyConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var defaultReport = PaymentProviderReadinessInspector.Inspect(emptyConfig);
        Assert.False(defaultReport.AnyProviderReady);
        Assert.All(defaultReport.Providers, p => Assert.Equal("fail_closed_unconfigured", p.ReadinessState));

        var partialStripeConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:Providers:Stripe:Enabled"] = "true",
                ["Payments:Providers:Stripe:ApiKey"] = "sk_test_only",
                ["Payments:Providers:Stripe:WebhookSigningSecret"] = "whsec_test_only",
                ["Payments:Providers:AppleAppStore:Enabled"] = "true",
                ["Payments:Providers:AppleAppStore:IssuerId"] = "iss",
                ["Payments:Providers:AppleAppStore:KeyId"] = "kid",
                ["Payments:Providers:AppleAppStore:BundleId"] = "com.andril.app",
                ["Payments:Providers:AppleAppStore:SigningKeyPem"] = "pem"
            })
            .Build();
        var configuredReport = PaymentProviderReadinessInspector.Inspect(partialStripeConfig);
        Assert.True(configuredReport.AnyProviderReady);
        Assert.Equal("ready_hmac_webhook", configuredReport.Providers.Single(p => p.Provider == "stripe").ReadinessState);
        Assert.Equal("credentials_present_adapter_required", configuredReport.Providers.Single(p => p.Provider == "apple_app_store").ReadinessState);
        Assert.Equal("fail_closed_unconfigured", configuredReport.Providers.Single(p => p.Provider == "google_play").ReadinessState);
    }

    [Fact]
    public async Task StripeHmacPaymentAdapter_EnforcesConfiguredSecretSignatureTimestampAndReplayConsistency()
    {
        var unconfigured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var unconfiguredAdapter = new StripeHmacPaymentAdapter(unconfigured, new InMemoryWebhookReplayGuard(), TimeProvider.System);
        var exUnconfigured = await Assert.ThrowsAsync<FinancialContractException>(() =>
            unconfiguredAdapter.VerifyAsync("{}", CancellationToken.None));
        Assert.Equal("psp_provider_contract", exUnconfigured.Code);

        const string secret = "whsec_security_test_001";
        var now = DateTimeOffset.UtcNow;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:Providers:Stripe:Enabled"] = "true",
                ["Payments:Providers:Stripe:ApiKey"] = "sk_test_001",
                ["Payments:Providers:Stripe:WebhookSigningSecret"] = secret
            })
            .Build();
        var guard = new InMemoryWebhookReplayGuard();
        var adapter = new StripeHmacPaymentAdapter(config, guard, new FixedClock(now));

        var purchaseId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var payload = new StripeHmacPaymentAdapter.StripeVerifiedEventPayload(
            "evt_1", "txn_1", purchaseId, accountId, "full-monthly", "USD", 2499, "Successful",
            now, now.AddDays(30));
        var validEnvelope = StripeHmacPaymentAdapter.CreateSignedEnvelope(secret, now.ToUnixTimeSeconds(), payload);
        var verified = await adapter.VerifyAsync(validEnvelope, CancellationToken.None);
        Assert.Equal("stripe", verified.Provider);
        Assert.Equal("evt_1", verified.EventId);
        Assert.Equal(PaymentOutcome.Successful, verified.Outcome);

        // Wrong secret signature is rejected:
        var forgedEnvelope = StripeHmacPaymentAdapter.CreateSignedEnvelope("whsec_wrong", now.ToUnixTimeSeconds(), payload);
        var exForged = await Assert.ThrowsAsync<FinancialContractException>(() =>
            adapter.VerifyAsync(forgedEnvelope, CancellationToken.None));
        Assert.Equal("unverified_event", exForged.Code);

        // Stale timestamp outside 5-minute window is rejected:
        var expiredEnvelope = StripeHmacPaymentAdapter.CreateSignedEnvelope(secret, now.AddMinutes(-10).ToUnixTimeSeconds(), payload);
        var exExpired = await Assert.ThrowsAsync<FinancialContractException>(() =>
            adapter.VerifyAsync(expiredEnvelope, CancellationToken.None));
        Assert.Equal("unverified_event", exExpired.Code);

        // Reusing evt_1 with modified minorUnits detects payload tampering:
        var tamperedPayload = payload with { MinorUnits = 1 };
        var tamperedEnvelope = StripeHmacPaymentAdapter.CreateSignedEnvelope(secret, now.ToUnixTimeSeconds(), tamperedPayload);
        var exReplayConflict = await Assert.ThrowsAsync<FinancialContractException>(() =>
            adapter.VerifyAsync(tamperedEnvelope, CancellationToken.None));
        Assert.Equal("event_replay_conflict", exReplayConflict.Code);
    }

    [Fact]
    public async Task StripeWebhookEndpoint_RejectsInvalidSignature401_AndFailsClosed503WithoutSecret()
    {
        var unconfiguredBuilder = WebApplication.CreateBuilder();
        unconfiguredBuilder.WebHost.UseTestServer();
        unconfiguredBuilder.Configuration.AddInMemoryCollection(
        [
            new("Economy:Runtime:Enabled", "true"),
            new("ConnectionStrings:AndrilEconomy", "Host=127.0.0.1;Database=unused;Username=unused")
        ]);
        unconfiguredBuilder.Services.AddHttpContextAccessor();
        unconfiguredBuilder.Services.AddAuthorization();
        unconfiguredBuilder.Services.AddSupabaseAuthentication(unconfiguredBuilder.Configuration, isDevelopment: true);
        unconfiguredBuilder.Services.AddSupabaseIdentityVerification(unconfiguredBuilder.Configuration, isDevelopment: true);
        unconfiguredBuilder.Services.AddSingleton(TimeProvider.System);
        unconfiguredBuilder.Services.AddVerifiedEconomyRuntime(unconfiguredBuilder.Configuration);
        await using var unconfiguredApp = unconfiguredBuilder.Build();
        unconfiguredApp.MapVerifiedEconomyRuntime();
        await unconfiguredApp.StartAsync();

        using var unconfiguredClient = unconfiguredApp.GetTestClient();
        using var res503 = await unconfiguredClient.PostAsync(
            "/api/v1/economy/webhooks/stripe",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res503.StatusCode);

        var configuredBuilder = WebApplication.CreateBuilder();
        configuredBuilder.WebHost.UseTestServer();
        configuredBuilder.Configuration.AddInMemoryCollection(
        [
            new("Economy:Runtime:Enabled", "true"),
            new("ConnectionStrings:AndrilEconomy", "Host=127.0.0.1;Database=unused;Username=unused"),
            new("Payments:Providers:Stripe:Enabled", "true"),
            new("Payments:Providers:Stripe:ApiKey", "sk_test_002"),
            new("Payments:Providers:Stripe:WebhookSigningSecret", "whsec_endpoint_test")
        ]);
        configuredBuilder.Services.AddHttpContextAccessor();
        configuredBuilder.Services.AddAuthorization();
        configuredBuilder.Services.AddSupabaseAuthentication(configuredBuilder.Configuration, isDevelopment: true);
        configuredBuilder.Services.AddSupabaseIdentityVerification(configuredBuilder.Configuration, isDevelopment: true);
        configuredBuilder.Services.AddSingleton(TimeProvider.System);
        configuredBuilder.Services.AddVerifiedEconomyRuntime(configuredBuilder.Configuration);
        await using var configuredApp = configuredBuilder.Build();
        configuredApp.MapVerifiedEconomyRuntime();
        await configuredApp.StartAsync();

        using var client = configuredApp.GetTestClient();
        using var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/economy/webhooks/stripe")
        {
            Content = new StringContent("{\"eventId\":\"evt_bad\"}", Encoding.UTF8, "application/json")
        };
        badReq.Headers.Add("Stripe-Signature", "t=1,v1=" + new string('0', 64));
        using var res401 = await client.SendAsync(badReq);
        Assert.Equal(HttpStatusCode.Unauthorized, res401.StatusCode);
    }

    private sealed class FixedClock(DateTimeOffset utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utc;
    }
}
