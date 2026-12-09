using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Andril.API.Extensions;
using Andril.API.Integrations.Payments;
using Andril.Economy.Premium;
using Andril.Economy.VirtualGifts;
using Andril.Persistence.Deployment;
using Andril.Persistence.Repositories.Economy;
using Andril.SecurityTests.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Andril.SecurityTests;

public sealed class WorkstreamBDbAndStorageClosureSecurityTests
{
    [Fact]
    public void DatabaseDeploymentPlan_CoversAll20Tracks_WithUniqueHistoryTablesAndNoPendingModelChanges()
    {
        Assert.Equal(20, DatabaseDeploymentPlan.OrderedTracks.Count);
        var verification = DatabaseDeploymentPlan.VerifyAllTracksOffline();
        Assert.Equal(20, verification.TrackCount);
        Assert.True(verification.AllClean, string.Join("; ", verification.FailedTracks));
    }

    [Fact]
    public void StripeAdapter_SupportsNativeStripeEventEnvelopes_AndFailsClosedWithoutValidCheckoutApiKey()
    {
        var purchaseId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var nativeStripeJson = JsonSerializer.Serialize(new
        {
            id = "evt_live_native_01",
            type = "checkout.session.completed",
            data = new
            {
                @object = new
                {
                    id = "cs_test_01",
                    payment_intent = "pi_test_01",
                    currency = "usd",
                    amount_total = 499,
                    metadata = new
                    {
                        purchase_id = purchaseId.ToString("D"),
                        account_id = accountId.ToString("D"),
                        product = "coins_550"
                    }
                }
            }
        });

        Assert.True(StripeHmacPaymentAdapter.TryNormalizePayload(Encoding.UTF8.GetBytes(nativeStripeJson), out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal("evt_live_native_01", parsed!.EventId);
        Assert.Equal("pi_test_01", parsed.TransactionId);
        Assert.Equal(purchaseId, parsed.PurchaseId);
        Assert.Equal(accountId, parsed.AccountId);
        Assert.Equal("coins_550", parsed.Product);
        Assert.Equal("usd", parsed.Currency);
        Assert.Equal(499, parsed.MinorUnits);
        Assert.Equal("Successful", parsed.Outcome);

        var placeholderConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:Providers:Stripe:Enabled"] = "true",
                ["Payments:Providers:Stripe:WebhookSigningSecret"] = "whsec_synthetic_valid_0123456789abcdef",
                ["Payments:Providers:Stripe:ApiKey"] = "replace-with-placeholder"
            })
            .Build();
        Assert.Throws<FinancialContractException>(() =>
            StripeCheckoutSessionBoundary.EnsureCheckoutReady(
                placeholderConfig,
                new StripeCheckoutSessionBoundary.StripeCheckoutIntentRequest(accountId, purchaseId, "coins_550", "USD", 499)));

        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:Providers:Stripe:Enabled"] = "true",
                ["Payments:Providers:Stripe:WebhookSigningSecret"] = "whsec_synthetic_valid_0123456789abcdef",
                ["Payments:Providers:Stripe:ApiKey"] = "sk_test_synthetic_valid_stripe_key_012345"
            })
            .Build();
        StripeCheckoutSessionBoundary.EnsureCheckoutReady(
            validConfig,
            new StripeCheckoutSessionBoundary.StripeCheckoutIntentRequest(accountId, purchaseId, "coins_550", "USD", 499));
    }

    [Fact]
    public async Task EconomyRuntime_OptInCatalogueContracts_AndGiftCatalog_PreserveDefaultFailClosedBoundaries()
    {
        var baseConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:AndrilAccounts"] = "Host=127.0.0.1;Port=5432;Database=offline_check;Username=unused;Password=unused",
                ["Economy:Runtime:Enabled"] = "true"
            })
            .Build();

        var defaultServices = new ServiceCollection();
        defaultServices.AddLogging();
        defaultServices.AddVerifiedEconomyRuntime(baseConfig);
        await using (var defaultProvider = defaultServices.BuildServiceProvider())
        {
            using var scope = defaultProvider.CreateScope();
            Assert.Null(scope.ServiceProvider.GetService<IApprovedUpgradeBilling>());
            Assert.Null(scope.ServiceProvider.GetService<IApprovedRenewalEvidence>());
            Assert.NotNull(scope.ServiceProvider.GetService<IVirtualGiftCatalog>());
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AndrilAccounts"] = "Host=127.0.0.1;Port=5432;Database=offline_check;Username=unused;Password=unused",
            ["Economy:Runtime:Enabled"] = "true",
            ["Economy:Billing:EnableApprovedCatalogueContracts"] = "true"
        });
        builder.Services.AddAuthentication("TestScheme")
            .AddScheme<AuthenticationSchemeOptions, UnauthenticatedTestAuthHandler>("TestScheme", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddVerifiedEconomyRuntime(builder.Configuration);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedEconomyRuntime();
        await app.StartAsync();

        using (var scope = app.Services.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetService<IApprovedUpgradeBilling>());
            Assert.NotNull(scope.ServiceProvider.GetService<IApprovedRenewalEvidence>());
        }

        var unauthCatalog = await app.GetTestClient().GetAsync("/api/v1/economy/gifts/catalog");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthCatalog.StatusCode);
    }

    [Fact]
    public async Task ReadinessCheck_SurfacesPhotoProcessorDispositionWithoutSecrets()
    {
        using var auth = new AuthenticationFactory();
        using var host = auth.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        var readyCtx = await host.Server.SendAsync(http =>
        {
            http.Request.Method = "GET";
            http.Request.Path = "/health/ready";
            http.Request.Scheme = "https";
            http.Request.Host = new("localhost");
        });
        var body = await new StreamReader(readyCtx.Response.Body).ReadToEndAsync();
        using var doc = JsonDocument.Parse(body);
        var storage = doc.RootElement.GetProperty("checks").GetProperty("storage");
        Assert.Equal("fail_closed_unconfigured", storage.GetProperty("profilePhotoProcessor").GetString());
    }

    private sealed class UnauthenticatedTestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            => Task.FromResult(AuthenticateResult.NoResult());
    }
}
