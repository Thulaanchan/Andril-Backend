using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Andril.API.Extensions;
using Andril.API.Integrations.Payments;
using Andril.Common.Accounts.Onboarding;
using Andril.Economy.Payments;
using Andril.Economy.Premium;
using Andril.Economy.Wallet;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamDPaymentsAndWebhookPostgresTests
{
    [Fact]
    public void WorkstreamDDbContexts_HaveNoPendingModelChanges()
    {
        var accountsOptions = new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_check;Username=unused", npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity"))
            .Options;
        using var accountsDb = new AccountsDbContext(accountsOptions);
        Assert.False(accountsDb.Database.HasPendingModelChanges());

        var economyOptions = new DbContextOptionsBuilder<EconomyDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_check;Username=unused", npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy"))
            .Options;
        using var economyDb = new EconomyDbContext(economyOptions);
        Assert.False(economyDb.Database.HasPendingModelChanges());
        Assert.Equal(
            new[] { "20261126160000_InitialEconomy", "20261129010000_Phase04FinancialJournals", "20261202010300_HardenEconomyAndPremiumSecurity", "20261209060000_GiftDeliveryOutbox" },
            economyDb.Database.GetMigrations().ToArray());
    }

    [LocalPostgresFact]
    public async Task StripeWebhookIngestion_ReplayPersistence_EntitlementPublishAndRefundWithoutCoinClawback_WorkEndToEndOnPostgres()
    {
        await using var f = await Phase04FinancialPostgresTests.Fixture.Create();
        await f.Credit(f.A, 100);

        var entitlementSql = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "install-canonical-entitlements.sql"));
        var roleName = "andril_b04_wsd_" + Guid.NewGuid().ToString("N")[..10];
        var rolePassword = "Wsd_" + Guid.NewGuid().ToString("N");

        await using (var owner = new NpgsqlConnection(f.Connection))
        {
            await owner.OpenAsync();
            await using (var installCmd = new NpgsqlCommand(entitlementSql, owner))
                await installCmd.ExecuteNonQueryAsync();

            await using var roleCmd = new NpgsqlCommand($"""
                CREATE ROLE "{roleName}" LOGIN PASSWORD '{rolePassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA andril_identity TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_identity.reserve_webhook_replay(varchar,varchar,varchar,timestamptz) TO "{roleName}";
                """, owner);
            await roleCmd.ExecuteNonQueryAsync();
        }

        // Restricted role cannot touch economy_webhook_replays directly, only invoke SECURITY DEFINER helper:
        var restrictedConn = new NpgsqlConnectionStringBuilder(f.Connection)
        {
            Username = roleName,
            Password = rolePassword,
            Pooling = false
        }.ConnectionString;

        await using (var restricted = new NpgsqlConnection(restrictedConn))
        {
            await restricted.OpenAsync();
            await using var dmlDenied = new NpgsqlCommand("SELECT COUNT(*) FROM andril_identity.economy_webhook_replays", restricted);
            await Assert.ThrowsAnyAsync<PostgresException>(() => dmlDenied.ExecuteScalarAsync());

            await using var rpcOk = new NpgsqlCommand(
                "SELECT andril_identity.reserve_webhook_replay('stripe', @eid, @hash, @now)", restricted);
            rpcOk.Parameters.AddWithValue("eid", "evt_rpc_probe");
            rpcOk.Parameters.AddWithValue("hash", new string('a', 64));
            rpcOk.Parameters.AddWithValue("now", f.Clock.GetUtcNow());
            Assert.Equal("Verified", await rpcOk.ExecuteScalarAsync());
        }

        const string stripeSecret = "whsec_pg_stripe_live_test";
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
        [
            new("Economy:Runtime:Enabled", "true"),
            new("ConnectionStrings:AndrilEconomy", f.Connection),
            new("Payments:Providers:Stripe:Enabled", "true"),
            new("Payments:Providers:Stripe:ApiKey", "sk_test_pg"),
            new("Payments:Providers:Stripe:WebhookSigningSecret", stripeSecret)
        ]);
        builder.Services.AddAuthentication("Test").AddScheme<TestAuthOptions, TestAuthHandler>("Test", o => o.Subject = f.SubjectA);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<TimeProvider>(f.Clock);
        builder.Services.AddScoped<ICurrentUser>(_ => new FixedUser(f.SubjectA));
        builder.Services.AddScoped<IOnboardingIdentity>(_ => new FixedIdentity(f.SubjectA));
        builder.Services.AddScoped<IWalletAccountResolver>(_ => new FixedAccountResolver(f.A));
        builder.Services.AddVerifiedEconomyRuntime(builder.Configuration, isDevelopment: false);
        builder.Services.AddScoped<IPhase04FinancialAuthority>(_ => f.Authority);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedEconomyRuntime();
        await app.StartAsync();

        using var client = app.GetTestClient();

        // 1. Create pending premium purchase via authenticated account A:
        var reqKey = Guid.NewGuid();
        using var createRes = await client.PostAsJsonAsync("/api/v1/economy/purchases", new
        {
            requestKey = reqKey,
            product = "full-monthly"
        });
        Assert.Equal(HttpStatusCode.OK, createRes.StatusCode);
        var created = await createRes.Content.ReadFromJsonAsync<PurchaseReceiptDto>();
        Assert.NotNull(created);
        Assert.Equal("Pending", created!.Verification);

        var catalogPlan = PremiumReferenceCatalogue.Find("full-monthly");
        var now = f.Clock.GetUtcNow();

        // 2. Send signed Stripe webhook for Successful event -> verifies, fulfills coverage AND syncs premium_entitlements:
        var successPayload = new StripeHmacPaymentAdapter.StripeVerifiedEventPayload(
            "evt_stripe_success_1",
            "pi_stripe_1",
            created.Id,
            f.A,
            "full-monthly",
            "USD",
            catalogPlan.UsdMinorUnits,
            "Successful",
            now,
            now.AddDays(30));
        using (var webhookRes = await SendSignedWebhookAsync(client, stripeSecret, now, successPayload))
        {
            Assert.Equal(HttpStatusCode.OK, webhookRes.StatusCode);
            var fulfilled = await webhookRes.Content.ReadFromJsonAsync<PurchaseReceiptDto>();
            Assert.Equal("Successful", fulfilled!.Verification);
            Assert.Equal("Complete", fulfilled.Fulfillment);
        }

        // Verify premium_entitlements row synced cleanly:
        await using (var ecoCheck = f.Open())
        {
            var ent = await ecoCheck.PremiumEntitlements.AsNoTracking().SingleOrDefaultAsync(e => e.AccountId == f.A);
            Assert.NotNull(ent);
            Assert.True(ent!.IsActive);
            Assert.Equal(SubscriptionTier.PremiumAnnual, ent.Tier);
            Assert.Equal("stripe", ent.Provider);
        }

        // 3. Replaying exact same event returns duplicate_ignored; changing minorUnits with same eventId returns 409 Conflict across new guard instance:
        using (var dupRes = await SendSignedWebhookAsync(client, stripeSecret, now, successPayload))
        {
            Assert.Equal(HttpStatusCode.OK, dupRes.StatusCode);
            var dupJson = await dupRes.Content.ReadAsStringAsync();
            Assert.Contains("duplicate_ignored", dupJson);
        }

        await using (var freshGuardDb = f.Open())
        {
            var freshGuard = new PostgresWebhookReplayGuard(freshGuardDb);
            var tampered = JsonSerializer.Serialize(successPayload with { MinorUnits = 1 });
            var tamperedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tampered)));
            var (reserved, decision) = await freshGuard.TryReserveAsync("stripe", "evt_stripe_success_1", tamperedHash, now);
            Assert.False(reserved);
            Assert.Equal(WebhookVerificationDecision.PayloadMismatch, decision);
        }

        // 4. Signed Refunded webhook revokes coverage + entitlement while preserving coin balance (no invented coin clawback) and logs reconciliation:
        var refundPayload = successPayload with
        {
            EventId = "evt_stripe_refund_1",
            Outcome = "Refunded",
            EffectiveAt = null,
            ExpiresAt = null
        };
        using (var refundRes = await SendSignedWebhookAsync(client, stripeSecret, now, refundPayload))
        {
            Assert.Equal(HttpStatusCode.OK, refundRes.StatusCode);
            var refundReceipt = await refundRes.Content.ReadFromJsonAsync<PurchaseReceiptDto>();
            Assert.Equal("Refunded", refundReceipt!.Verification);
            Assert.Equal("ReconciliationRequired", refundReceipt.Fulfillment);
        }

        Assert.Equal(100, await f.Balance(f.A));
        await using (var ecoCheck = f.Open())
        {
            var ent = await ecoCheck.PremiumEntitlements.AsNoTracking().SingleOrDefaultAsync(e => e.AccountId == f.A);
            Assert.NotNull(ent);
            Assert.False(ent!.IsActive);
            Assert.Equal(SubscriptionTier.Free, ent.Tier);
        }

        using var reconRes = await client.GetAsync("/api/v1/economy/reconciliation");
        Assert.Equal(HttpStatusCode.OK, reconRes.StatusCode);
        var reconBody = await reconRes.Content.ReadAsStringAsync();
        Assert.Contains("verified_refunded", reconBody);
    }

    private static async Task<HttpResponseMessage> SendSignedWebhookAsync(
        HttpClient client,
        string secret,
        DateTimeOffset nowUtc,
        StripeHmacPaymentAdapter.StripeVerifiedEventPayload payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var sig = HmacSha256WebhookVerifier.ComputeTimestampedSignatureHeader(
            secret, nowUtc.ToUnixTimeSeconds(), Encoding.UTF8.GetBytes(json));
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/economy/webhooks/stripe")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("Stripe-Signature", sig);
        return await client.SendAsync(req);
    }

    private sealed record PurchaseReceiptDto(Guid Id, Guid Account, string Product, string Verification, string Fulfillment, DateTimeOffset CreatedAt);

    private sealed class FixedUser(Guid subject) : ICurrentUser
    {
        public Guid? UserId => subject;
        public bool IsAuthenticated => true;
    }

    private sealed class FixedIdentity(Guid subject) : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid value) => value == subject;
    }

    private sealed class FixedAccountResolver(Guid accountId) : IWalletAccountResolver
    {
        public Task<Guid> ResolveAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(accountId);
    }

    private sealed class TestAuthOptions : AuthenticationSchemeOptions
    {
        public Guid Subject { get; set; }
    }

    private sealed class TestAuthHandler(IOptionsMonitor<TestAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<TestAuthOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([new Claim("sub", Options.Subject.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
