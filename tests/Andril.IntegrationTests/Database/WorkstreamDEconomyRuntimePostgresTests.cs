using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Andril.API.Extensions;
using Andril.Common.Accounts.Onboarding;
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

public sealed class WorkstreamDEconomyRuntimePostgresTests
{
    [LocalPostgresFact]
    public async Task Phase04EconomyRuntime_ConcurrentSettlementsGiftsAndRefundReconciliation_PreserveLedgerIntegrity()
    {
        await using var f = await Phase04FinancialPostgresTests.Fixture.Create();
        await f.Credit(f.A, 150);

        // Concurrent atomic transfers + gift within approved module limits: gift debits sender without crediting recipient wallet.
        var giftTask = f.With(s => s.SettleAsync(f.Request("learning", SettlementKind.Gift)));
        var transferTask1 = f.With(s => s.SettleAsync(f.Request("learning", SettlementKind.Transfer)));
        var transferTask2 = f.With(s => s.SettleAsync(f.Request("hobbies", SettlementKind.Transfer)));
        await Task.WhenAll(giftTask, transferTask1, transferTask2);

        Assert.Equal(120, await f.Balance(f.A));
        Assert.Equal(20, await f.Balance(f.B));
        Assert.Equal(3, await f.Count("coin_settlements"));
        Assert.Equal(1, await f.Count("gift_transactions"));

        // Refund on already-fulfilled coin purchase routes cleanly to ReconciliationRequired without invented coin clawback.
        var purchase = await f.Buy("fixture-coins");
        f.Adapter.Event = f.Event(purchase);
        await f.With(s => s.AcceptProviderEventAsync("fixture", f.Adapter));
        await f.With(s => s.FulfillAsync(f.A, purchase.Id));
        Assert.Equal(220, await f.Balance(f.A));

        f.Adapter.Event = f.Event(purchase) with
        {
            EventId = "refund-" + purchase.Id,
            Outcome = PaymentOutcome.Refunded
        };
        var refunded = await f.With(s => s.AcceptProviderEventAsync("refund-webhook", f.Adapter));
        Assert.Equal("Refunded", refunded.Verification);
        Assert.Equal("ReconciliationRequired", refunded.Fulfillment);
        Assert.Equal(220, await f.Balance(f.A));
        Assert.Equal(1, await f.Count("financial_reconciliation"));
    }

    [LocalPostgresFact]
    public async Task EconomyEntitlementRuntime_CanonicalAccountResolverAndActiveCoverageEndpoint_EnforceNoStoreAndIsolation()
    {
        await using var f = await Phase04FinancialPostgresTests.Fixture.Create();
        await f.Premium("full-monthly");

        // Install canonical entitlement table (excluded from EF migrations) and seed distinct entitlement on Account B.
        var entitlementSql = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "install-canonical-entitlements.sql"));
        await using (var conn = new NpgsqlConnection(f.Connection))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(entitlementSql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var eco = f.Open())
        {
            var repo = new PostgresEntitlementRepository(eco);
            var recB = EntitlementRecord.CreateDefault(f.B, f.Clock.GetUtcNow());
            recB.ActivateSubscription(SubscriptionTier.PremiumAnnual, f.Clock.GetUtcNow().AddDays(90), "stripe", "ext_b", f.Clock.GetUtcNow());
            await repo.UpsertAsync(recB);
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
        [
            new("Economy:Runtime:Enabled", "true"),
            new("ConnectionStrings:AndrilEconomy", f.Connection)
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
        using var res = await client.GetAsync("/api/v1/economy/entitlements/me");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("no-store", res.Headers.CacheControl?.ToString() ?? string.Empty);

        var body = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain(f.A.ToString(), body);
        Assert.DoesNotContain(f.SubjectA.ToString(), body);
        Assert.DoesNotContain("stripe", body);

        var payload = await res.Content.ReadFromJsonAsync<EntitlementProjection>();
        Assert.NotNull(payload);
        Assert.True(payload.IsPremium);
        Assert.True(payload.IsActive);
        Assert.Single(payload.ActiveCoverages);
        Assert.Equal("full", payload.ActiveCoverages[0].Coverage);

        // Verify fail-closed PSP adapter rejects purchase verify with 503 ServiceUnavailable when no PSP secret is configured.
        using var p = await client.PostAsJsonAsync("/api/v1/economy/purchases/00000000-0000-0000-0000-000000000001/verify",
            new { evidence = "synthetic-client-token" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, p.StatusCode);
    }

    private sealed record EntitlementProjection(
        string Tier,
        bool IsPremium,
        bool IsActive,
        DateTimeOffset? ExpiresAtUtc,
        string Provider,
        CoverageItem[] ActiveCoverages);

    private sealed record CoverageItem(string Coverage, DateTimeOffset EffectiveAtUtc, DateTimeOffset ExpiresAtUtc, bool RenewalCancelled);

    private sealed class FixedUser(Guid subject) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => subject;
    }

    private sealed class FixedIdentity(Guid subject) : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid userId) => userId == subject;
    }

    private sealed class FixedAccountResolver(Guid account) : IWalletAccountResolver
    {
        public Task<Guid> ResolveAccountIdAsync(CancellationToken cancellationToken = default) => Task.FromResult(account);
    }

    private sealed class TestAuthOptions : AuthenticationSchemeOptions
    {
        public Guid Subject { get; set; }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<TestAuthOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<TestAuthOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, Options.Subject.ToString()),
                new Claim("sub", Options.Subject.ToString())
            ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
