using System.Data.Common;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Andril.API.Authentication;
using Andril.API.Extensions;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Economy.Premium;
using Andril.Economy.Wallet;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class Phase04FinancialPostgresTests
{
    [LocalPostgresFact]
    public async Task SignedHttpUsesConfirmedAccountRejectsInjectionAndBindsPaymentToOwnedPurchase()
    {
        await using var f = await Fixture.Create(); await f.Credit(f.A, 100);
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
        var key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
        { o.MapInboundClaims = false; o.TokenValidationParameters = new() { ValidateIssuer = true, ValidIssuer = "finance-test", ValidateAudience = true, ValidAudience = "finance-test", ValidateIssuerSigningKey = true, IssuerSigningKey = key, ValidateLifetime = true, ClockSkew = TimeSpan.Zero }; });
        builder.Services.AddAuthorization(); builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();
        builder.Services.AddScoped<IOnboardingIdentity, FixtureConfirmedIdentity>();
        builder.Services.AddScoped<IWalletAccountResolver>(_ => new FixtureAccountResolver(f.A));
        builder.Services.AddSingleton<TimeProvider>(f.Clock);
        builder.Services.AddDbContext<EconomyDbContext>(o => o.UseNpgsql(f.Connection, p => p.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy")));
        builder.Services.AddPhase04Finance(_ => f.Authority, _ => f.Catalogue, _ => f.Adapter);
        await using var app = builder.Build(); app.UseAuthentication(); app.UseAuthorization(); app.MapPhase04Finance(); await app.StartAsync();
        using var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/economy/wallet")).StatusCode);
        var jwt = new JwtSecurityToken("finance-test", "finance-test", [new("sub", f.SubjectA.ToString()), new("role", "authenticated"), new("is_anonymous", "false")], expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new(key, SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
        using var balance = await client.GetAsync("/api/v1/economy/wallet"); Assert.Equal(HttpStatusCode.OK, balance.StatusCode);
        Assert.Contains("100", await balance.Content.ReadAsStringAsync()); Assert.Equal("no-store", balance.Headers.CacheControl!.ToString());
        var route = "/api/v1/economy/modules/learning/transfers";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route, new { recipientProfile = f.ProfileB, amount = 10, requestKey = Guid.NewGuid(), accountId = f.B })).StatusCode);
        var request = new { recipientProfile = f.ProfileB, amount = 10, requestKey = Guid.NewGuid() };
        using var sent = await client.PostAsJsonAsync(route, request); Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        var body = await sent.Content.ReadAsStringAsync(); Assert.DoesNotContain(f.A.ToString(), body); Assert.DoesNotContain(f.B.ToString(), body);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(route, request)).StatusCode); Assert.Equal(90, await f.Balance(f.A)); Assert.Equal(10, await f.Balance(f.B));
        f.Authority.Denial = "blocked";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route, new { recipientProfile = f.ProfileB, amount = 10, requestKey = Guid.NewGuid() })).StatusCode);
        f.Authority.Denial = null;
        var p = await f.Buy("fixture-coins"); f.Adapter.Event = f.Event(p) with { Account = f.B };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/v1/economy/purchases/{p.Id}/verify", new { evidence = "fixture" })).StatusCode);
        Assert.Equal(90, await f.Balance(f.A));
    }

    [LocalPostgresFact]
    public async Task WalletCreationCreditsDebitsAndConflictingReplayAreSerialized()
    {
        await using var f = await Fixture.Create();
        await Task.WhenAll(Enumerable.Range(0, 24).Select(async _ => { await using var db = f.Open(); await new PostgresCoinWalletRepository(db).CreateWalletAsync(f.A, f.Clock.GetUtcNow()); }));
        await Task.WhenAll(Enumerable.Range(0, 24).Select(async i => { await using var db = f.Open(); await new PostgresCoinWalletRepository(db).ExecuteCreditAsync(f.A, 10, CoinTransactionType.PurchaseCredit, "fixture", "credit-" + i, "fixture", f.Clock.GetUtcNow()); }));
        Assert.Equal(240, await f.Balance(f.A));
        await Task.WhenAll(Enumerable.Range(0, 24).Select(async i => { await using var db = f.Open(); await new PostgresCoinWalletRepository(db).ExecuteDebitAsync(f.A, 10, CoinTransactionType.TransferDebit, "fixture", "debit-" + i, "fixture", f.Clock.GetUtcNow()); }));
        Assert.Equal(0, await f.Balance(f.A));
        await using var check = f.Open(); var repo = new PostgresCoinWalletRepository(check);
        await Assert.ThrowsAsync<InvalidCoinOperationException>(() => repo.ExecuteCreditAsync(f.A, 11, CoinTransactionType.PurchaseCredit, "fixture", "credit-0", "fixture", f.Clock.GetUtcNow()));
        await Assert.ThrowsAsync<InsufficientCoinBalanceException>(() => repo.ExecuteDebitAsync(f.A, 1, CoinTransactionType.TransferDebit, "fixture", "overdraft", null, f.Clock.GetUtcNow()));
        Assert.Equal(48, await check.CoinTransactions.CountAsync());
        await Assert.ThrowsAsync<PostgresException>(() => check.Database.ExecuteSqlRawAsync("DELETE FROM andril_economy.coin_transactions"));
        Assert.Equal(48, await check.CoinTransactions.CountAsync());
    }

    [LocalPostgresFact]
    public async Task AllThreeModuleGiftsDebitSenderWithoutTransferableRecipientCreditAndPreservePrivateHistoryAndPendingNotification()
    {
        await using var f = await Fixture.Create(); await f.Credit(f.A, 1000);
        foreach (var module in new[] { "learning", "hobbies", "social" })
        {
            var request = f.Request(module, SettlementKind.Gift);
            var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => f.With(s => s.SettleAsync(request))));
            Assert.Single(results.Select(r => r.Id).Distinct());
            Assert.All(results, r => Assert.Equal("Pending", r.DeliveryState?.ToString()));
            var sent = Assert.Single(await f.With(s => s.ReadModuleHistoryAsync(f.A, module)));
            var received = Assert.Single(await f.With(s => s.ReadModuleHistoryAsync(f.B, module)));
            Assert.True(sent.Sent); Assert.False(received.Sent); Assert.Equal(f.ProfileFor(module, false), sent.RecipientProfile); Assert.Equal(module, sent.Module);
            Assert.Equal("pending", sent.DeliveryState);
            Assert.Equal("pending", received.DeliveryState);
        }
        Assert.Equal(970, await f.Balance(f.A)); Assert.Equal(0, await f.Balance(f.B));
        Assert.Equal(3, await f.Count("coin_settlements")); Assert.Equal(3, await f.Count("gift_transactions"));
        Assert.Equal(3, await f.Count("gift_delivery_outbox"));
        await using var db = f.Open();
        Assert.Equal(0, await db.CoinTransactions.CountAsync(r => r.Type == CoinTransactionType.VirtualGiftReceivedCredit));
        Assert.Equal(-30, await db.CoinTransactions.Where(r => r.Type == CoinTransactionType.VirtualGiftSentDebit).SumAsync(r => r.Amount));
        await using var tx = await db.Database.BeginTransactionAsync(); var sql = new FinanceSql(db); await sql.LockAccounts([f.A, f.B], default);
        Assert.Equal(3, await sql.Scalar<long>("SELECT count(*) FROM andril_economy.coin_settlements WHERE notification_pending", default));
    }

    [LocalPostgresFact]
    public async Task OppositeTransfersConserveCoinsAndIncompatibleReplayIsDenied()
    {
        await using var f = await Fixture.Create(); await f.Credit(f.A, 1000); await f.Credit(f.B, 1000);
        await Task.WhenAll(Enumerable.Range(0, 36).Select(i => f.With(s => s.SettleAsync(f.Request("hobbies", SettlementKind.Transfer, i % 2 == 1)))));
        Assert.Equal(1000, await f.Balance(f.A)); Assert.Equal(1000, await f.Balance(f.B)); Assert.Equal(36, await f.Count("coin_settlements"));
        var request = f.Request("hobbies", SettlementKind.Transfer); await f.With(s => s.SettleAsync(request));
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.SettleAsync(request with { Amount = 11 })));
        Assert.Equal(990, await f.Balance(f.A)); Assert.Equal(1010, await f.Balance(f.B));
    }

    [LocalPostgresFact]
    public async Task MissingAuthorityLimitsSelfIdentityAndStaleAuthorityFailWithoutSettlement()
    {
        await using var f = await Fixture.Create(); await f.Credit(f.A, 100);
        foreach (var denial in new[] { "missing_contract", "unaccepted_connection", "removed_relationship", "blocked", "ineligible_social", "deactivated", "suspended", "deleted" })
        { f.Authority.Denial = denial; await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.SettleAsync(f.Request("learning", SettlementKind.Transfer)))); }
        f.Authority.Denial = null; f.Authority.Limit = 1;
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.SettleAsync(f.Request("learning", SettlementKind.Gift))));
        f.Authority.Limit = 100; f.Authority.Self = true;
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.SettleAsync(f.Request("social", SettlementKind.Gift))));
        f.Authority.Self = false; f.Authority.RevokeAtFinalCheck = true;
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.SettleAsync(f.Request("hobbies", SettlementKind.Gift))));
        f.Authority.RevokeAtFinalCheck = false;
        Assert.Equal(100, await f.Balance(f.A)); Assert.Equal(0, await f.Balance(f.B)); Assert.Equal(0, await f.Count("coin_settlements")); Assert.Equal(0, await f.Count("gift_transactions"));
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.SettleAsync(f.Request("other", SettlementKind.Transfer))));
    }

    [LocalPostgresFact]
    public async Task VerifiedCallbacksAndRecoveryFulfillCoinsOnceAndRejectMismatchedEvents()
    {
        await using var f = await Fixture.Create(); var requestKey = Guid.NewGuid();
        var purchases = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => f.With(s => s.CreatePurchaseAsync(f.A, requestKey, "fixture-coins", f.Catalogue, f.Adapter))));
        Assert.Single(purchases.Select(purchase => purchase.Id).Distinct()); var p = purchases[0];
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.FulfillAsync(f.A, p.Id)));
        var e = f.Event(p);
        foreach (var bad in new[] { e with { MinorUnits = 2 }, e with { Currency = "EUR" }, e with { Product = "foreign" }, e with { Account = f.B } })
        { f.Adapter.Event = bad; await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.AcceptProviderEventAsync("fixture", f.Adapter))); }
        f.Adapter.Event = e;
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => f.With(s => s.AcceptProviderEventAsync("fixture", f.Adapter))));
        Assert.Equal(0, await f.Balance(f.A));
        f.Authority.RevokeAtFinalCheck = true;
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.FulfillAsync(f.A, p.Id)));
        f.Authority.RevokeAtFinalCheck = false; Assert.Equal(0, await f.Balance(f.A));
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => f.With(s => s.FulfillAsync(f.A, p.Id))));
        Assert.Equal(100, await f.Balance(f.A)); Assert.Equal(1, await f.Count("payment_events"));
        Assert.Single(await f.With(s => s.ReadPurchaseHistoryAsync(f.A, "coins")));
        Assert.Empty(await f.With(s => s.ReadPurchaseHistoryAsync(f.A, "premium")));
        Assert.Empty(await f.With(s => s.ReadPurchaseHistoryAsync(f.B)));
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.ReadPurchaseAsync(f.B, p.Id)));
        f.Adapter.Event = e with { Outcome = PaymentOutcome.Cancelled }; await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.AcceptProviderEventAsync("fixture", f.Adapter)));
        f.Adapter.Event = e with { EventId = Guid.NewGuid().ToString(), Outcome = PaymentOutcome.Failed };
        var after = await f.With(s => s.AcceptProviderEventAsync("fixture", f.Adapter)); Assert.Equal("Successful", after.Verification); Assert.Equal("Complete", after.Fulfillment);
    }

    [LocalPostgresFact]
    public async Task MixedConcurrentGiftsAndTransfersCannotOverspendOrCreatePartialEntries()
    {
        await using var f = await Fixture.Create(); await f.Credit(f.A, 50);
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            try { await f.With(s => s.SettleAsync(f.Request("learning", i % 2 == 0 ? SettlementKind.Gift : SettlementKind.Transfer))); return true; }
            catch (InsufficientCoinBalanceException) { return false; }
        }));
        Assert.Equal(5, results.Count(passed => passed)); Assert.Equal(7, results.Count(passed => !passed));
        Assert.Equal(0, await f.Balance(f.A)); Assert.Equal(5, await f.Count("coin_settlements"));
        await using var check = f.Open();
        var transferCount = await check.CoinTransactions.CountAsync(r => r.Type == CoinTransactionType.TransferCredit);
        var giftCount = await check.CoinTransactions.CountAsync(r => r.Type == CoinTransactionType.VirtualGiftSentDebit);
        Assert.Equal(5, transferCount + giftCount);
        Assert.Equal(transferCount * 10, await f.Balance(f.B));
        Assert.Equal(0, await check.CoinTransactions.CountAsync(r => r.Type == CoinTransactionType.VirtualGiftReceivedCredit));
        Assert.Equal(1 + 5 + transferCount, await check.CoinTransactions.CountAsync());
        Assert.Equal(0, await check.CoinTransactions.Where(r => r.Type == CoinTransactionType.TransferDebit || r.Type == CoinTransactionType.TransferCredit).SumAsync(r => r.Amount));
        Assert.Equal(-10 * giftCount, await check.CoinTransactions.Where(r => r.Type == CoinTransactionType.VirtualGiftSentDebit).SumAsync(r => r.Amount));
    }

    [LocalPostgresFact]
    public async Task PendingFailedCancelledUnverifiedAndRefundedPaymentsCannotGrantCoins()
    {
        await using var f = await Fixture.Create();
        foreach (var outcome in new[] { PaymentOutcome.Pending, PaymentOutcome.Failed, PaymentOutcome.Cancelled, PaymentOutcome.Refunded, PaymentOutcome.Chargeback })
        { var p = await f.Buy("fixture-coins"); f.Adapter.Event = f.Event(p) with { Outcome = outcome }; await f.With(s => s.AcceptProviderEventAsync("fixture", f.Adapter)); await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.FulfillAsync(f.A, p.Id))); }
        Assert.Equal(0, await f.Balance(f.A)); f.Adapter.Event = null;
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.AcceptProviderEventAsync("untrusted", f.Adapter)));
    }

    [LocalPostgresFact]
    public async Task SpentRefundsCreateOneReconciliationAndNeverDebitRecipientsOrNegativeBalances()
    {
        await using var f = await Fixture.Create(); var p = await f.Buy("fixture-coins"); f.Adapter.Event = f.Event(p);
        await f.With(s => s.AcceptProviderEventAsync("fixture", f.Adapter)); await f.With(s => s.FulfillAsync(f.A, p.Id));
        await f.With(s => s.SettleAsync(f.Request("learning", SettlementKind.Transfer) with { Amount = 100 }));
        f.Adapter.Event = f.Event(p) with { EventId = Guid.NewGuid().ToString(), Outcome = PaymentOutcome.Refunded };
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => f.With(s => s.AcceptProviderEventAsync("fixture", f.Adapter))));
        Assert.Equal(0, await f.Balance(f.A)); Assert.Equal(100, await f.Balance(f.B)); Assert.Equal(1, await f.Count("financial_reconciliation"));
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.FulfillAsync(f.A, p.Id)));
    }

    [LocalPostgresFact]
    public async Task MultipleIndividualsFullNonOverlapExpiryAndCancellationPreserveIndependentCoverage()
    {
        await using var f = await Fixture.Create();
        foreach (var plan in new[] { "learning-monthly", "hobbies-monthly", "social-monthly" }) await f.Premium(plan);
        var coverage = await f.With(s => s.ReadCoverageAsync(f.A)); Assert.Equal(3, coverage.Count);
        await Assert.ThrowsAsync<FinancialContractException>(() => f.Buy("full-monthly"));
        await f.With(s => s.RecordRenewalCancellationAsync(f.A, coverage[0].Purchase, new FixtureRenewal()));
        Assert.True((await f.With(s => s.ReadCoverageAsync(f.A))).Single(c => c.Purchase == coverage[0].Purchase).RenewalCancelled);
        Assert.Equal(3, (await f.With(s => s.ReadCoverageAsync(f.A))).Count);
        f.Clock.Advance(TimeSpan.FromDays(40)); Assert.Empty(await f.With(s => s.ReadCoverageAsync(f.A)));
        await f.Premium("full-monthly"); Assert.Single(await f.With(s => s.ReadCoverageAsync(f.A)));
        await Assert.ThrowsAsync<FinancialContractException>(() => f.Buy("hobbies-monthly"));
        f.Clock.Advance(TimeSpan.FromDays(40)); await f.Premium("hobbies-monthly");
        Assert.Equal("hobbies", Assert.Single(await f.With(s => s.ReadCoverageAsync(f.A))).Coverage);
    }

    [LocalPostgresFact]
    public async Task UpgradeQuoteReplayAndConcurrentFulfillmentRequireVerifiedReplacement()
    {
        await using var f = await Fixture.Create(); await f.Premium("learning-monthly"); await f.Premium("hobbies-monthly"); var billing = new FixtureBilling { Credit = 100 };
        var q = await f.With(s => s.CreateUpgradeQuoteAsync(f.A, "full-monthly", billing)); Assert.NotNull(q);
        var competingQuote = await f.With(s => s.CreateUpgradeQuoteAsync(f.A, "full-monthly", billing)); Assert.NotNull(competingQuote);
        var key = Guid.NewGuid(); var p = await f.With(s => s.CreatePurchaseAsync(f.A, key, "full-monthly", f.Catalogue, f.Adapter, q.Id));
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.CreatePurchaseAsync(f.A, Guid.NewGuid(), "full-monthly", f.Catalogue, f.Adapter, competingQuote.Id)));
        Assert.Equal(p.Id, (await f.With(s => s.CreatePurchaseAsync(f.A, key, "full-monthly", f.Catalogue, f.Adapter, q.Id))).Id);
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.CreatePurchaseAsync(f.A, Guid.NewGuid(), "full-monthly", f.Catalogue, f.Adapter, q.Id)));
        f.Adapter.Event = f.Event(p) with { MinorUnits = 199 }; await f.With(s => s.AcceptProviderEventAsync("fixture", f.Adapter));
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.FulfillAsync(f.A, p.Id)));
        Assert.Equal(2, (await f.With(s => s.ReadCoverageAsync(f.A))).Count);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => f.With(s => s.FulfillAsync(f.A, p.Id, billing))));
        Assert.Equal("full", Assert.Single(await f.With(s => s.ReadCoverageAsync(f.A))).Coverage); Assert.Equal(1, billing.Transitions);
    }

    [LocalPostgresFact]
    public async Task ExcessCreditExpiredQuotesAndChangedSourcesCannotAutomaticallyUpgrade()
    {
        await using var f = await Fixture.Create(); await f.Premium("learning-monthly");
        Assert.Null(await f.With(s => s.CreateUpgradeQuoteAsync(f.A, "full-monthly", new FixtureBilling { Credit = 300 })));
        Assert.Equal(1, await f.Count("financial_reconciliation")); Assert.Single(await f.With(s => s.ReadCoverageAsync(f.A)));
        var q = await f.With(s => s.CreateUpgradeQuoteAsync(f.A, "full-monthly", new FixtureBilling { Credit = 50 })); Assert.NotNull(q);
        f.Clock.Advance(TimeSpan.FromMinutes(11));
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.CreatePurchaseAsync(f.A, Guid.NewGuid(), "full-monthly", f.Catalogue, f.Adapter, q.Id)));
        var q2 = await f.With(s => s.CreateUpgradeQuoteAsync(f.A, "full-monthly", new FixtureBilling { Credit = 50 })); Assert.NotNull(q2);
        var coverage = Assert.Single(await f.With(s => s.ReadCoverageAsync(f.A)));
        var p = await f.With(s => s.CreatePurchaseAsync(f.A, Guid.NewGuid(), "full-monthly", f.Catalogue, f.Adapter, q2.Id));
        await f.With(s => s.RecordRenewalCancellationAsync(f.A, coverage.Purchase, new FixtureRenewal()));
        f.Adapter.Event = f.Event(p) with { MinorUnits = 249 }; await f.With(s => s.AcceptProviderEventAsync("fixture", f.Adapter));
        await Assert.ThrowsAsync<FinancialContractException>(() => f.With(s => s.FulfillAsync(f.A, p.Id, new FixtureBilling())));
    }

    [LocalPostgresFact]
    public async Task FinancialJournalsDenyUnboundScopeAndRetainedDataDowngradeRollsBack()
    {
        await using var f = await Fixture.Create(); await f.Buy("fixture-coins");
        var restricted = await LocalAccountDatabase.CreateEconomyRuntimeConnectionAsync(f.Local.AdminConnection, f.Local.DatabaseName);
        await using var db = new EconomyDbContext(new DbContextOptionsBuilder<EconomyDbContext>().UseNpgsql(restricted,
            o => o.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy")).Options);
        await using (var tx = await db.Database.BeginTransactionAsync())
        { Assert.Equal(0, await new FinanceSql(db).Scalar<long>("SELECT count(*) FROM andril_economy.purchase_orders", default)); }
        await Assert.ThrowsAsync<PostgresException>(() => db.GetService<IMigrator>().MigrateAsync("20261126160000_InitialEconomy"));
        Assert.True(await db.Database.SqlQuery<bool>($"SELECT relforcerowsecurity AS \"Value\" FROM pg_class WHERE oid='andril_economy.purchase_orders'::regclass").SingleAsync());
    }

    [LocalPostgresFact]
    public async Task Phase05SignedHttpPurchaseRecoveryHistoryAndModuleGiftRemainOwnedAndReplaySafe()
    {
        await using var f = await Fixture.Create(); await f.Credit(f.A, 100);
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
        var key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
        { o.MapInboundClaims = false; o.TokenValidationParameters = new() { ValidateIssuer = true, ValidIssuer = "finance-test", ValidateAudience = true, ValidAudience = "finance-test", ValidateIssuerSigningKey = true, IssuerSigningKey = key, ValidateLifetime = true, ClockSkew = TimeSpan.Zero }; });
        builder.Services.AddAuthorization(); builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();
        builder.Services.AddScoped<IOnboardingIdentity, FixtureConfirmedIdentity>();
        builder.Services.AddScoped<IWalletAccountResolver>(_ => new FixtureAccountResolver(f.A));
        builder.Services.AddSingleton<TimeProvider>(f.Clock);
        builder.Services.AddDbContext<EconomyDbContext>(o => o.UseNpgsql(f.Connection, p => p.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy")));
        builder.Services.AddPhase04Finance(_ => f.Authority, _ => f.Catalogue, _ => f.Adapter);
        await using var app = builder.Build(); app.UseAuthentication(); app.UseAuthorization(); app.MapPhase04Finance(); await app.StartAsync();
        using var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/economy/wallet")).StatusCode);
        var jwt = new JwtSecurityToken("finance-test", "finance-test", [new("sub", f.SubjectA.ToString()), new("role", "authenticated"), new("is_anonymous", "false")], expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new(key, SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
        using var balance = await client.GetAsync("/api/v1/economy/wallet"); Assert.Equal(HttpStatusCode.OK, balance.StatusCode);
        Assert.Contains("100", await balance.Content.ReadAsStringAsync()); Assert.Equal("no-store", balance.Headers.CacheControl!.ToString());

        var catalogue = (await client.GetFromJsonAsync<PremiumReferencePlan[]>("/api/v1/economy/premium/catalogue"))!;
        Assert.Equal(PremiumReferenceCatalogue.Plans, catalogue);
        Assert.Equal(new[] { 149, 149, 149, 299, 799, 1499 }, catalogue.Select(p => p.UsdMinorUnits));
        using var created = await client.PostAsJsonAsync("/api/v1/economy/purchases", new { requestKey = Guid.NewGuid(), product = "fixture-coins" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var purchase = (await created.Content.ReadFromJsonAsync<PurchaseReceipt>())!;
        using var pending = await client.GetAsync($"/api/v1/economy/purchases/{purchase.Id}");
        Assert.Equal("Pending", (await pending.Content.ReadFromJsonAsync<PurchaseReceipt>())!.Verification);
        Assert.Empty((await client.GetFromJsonAsync<PurchaseReceipt[]>("/api/v1/economy/purchases"))!);
        f.Adapter.Event = f.Event(purchase);
        using var verified = await client.PostAsJsonAsync($"/api/v1/economy/purchases/{purchase.Id}/verify", new { evidence = "fixture" });
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        foreach (var _ in Enumerable.Range(0, 2))
        {
            using var recovered = await client.PostAsync($"/api/v1/economy/purchases/{purchase.Id}/recover", null);
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
            Assert.Equal("Complete", (await recovered.Content.ReadFromJsonAsync<PurchaseReceipt>())!.Fulfillment);
            Assert.Equal("no-store", recovered.Headers.CacheControl!.ToString());
        }
        Assert.Equal(200, await f.Balance(f.A));
        Assert.Single((await client.GetFromJsonAsync<PurchaseReceipt[]>("/api/v1/economy/purchases?filter=coins&limit=1&offset=0"))!);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/economy/purchases/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/economy/modules/fourth/transactions")).StatusCode);
        var gift = new { recipientProfile = f.ProfileB, requestKey = Guid.NewGuid(), product = "fixture-gift" };
        foreach (var _ in Enumerable.Range(0, 2))
        {
            using var sent = await client.PostAsJsonAsync("/api/v1/economy/modules/learning/gifts", gift);
            Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
            var body = await sent.Content.ReadAsStringAsync();
            Assert.DoesNotContain(f.A.ToString(), body); Assert.DoesNotContain(f.B.ToString(), body);
        }
        var history = (await client.GetFromJsonAsync<ModuleFinancialHistory[]>("/api/v1/economy/modules/learning/transactions"))!;
        Assert.Equal("Gift", Assert.Single(history).Kind);
        Assert.Empty((await client.GetFromJsonAsync<ModuleFinancialHistory[]>("/api/v1/economy/modules/hobbies/transactions"))!);
        Assert.Equal(190, await f.Balance(f.A));
        Assert.Equal(0, await f.Balance(f.B));
        Assert.Equal(1, await f.Count("coin_settlements"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync("/api/v1/economy/premium/upgrade-quotes", new { fullPlan = "full-monthly" })).StatusCode);
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        internal LocalAccountDatabase Local = null!; internal string Connection = "";
        internal Guid A, B, SubjectA = Guid.NewGuid(), SubjectB = Guid.NewGuid(), ProfileA = Guid.NewGuid(), ProfileB = Guid.NewGuid();
        private readonly Dictionary<string, (Guid A, Guid B)> moduleProfiles = new() { ["hobbies"] = (Guid.NewGuid(), Guid.NewGuid()), ["social"] = (Guid.NewGuid(), Guid.NewGuid()) };
        internal Guid ProfileFor(string module, bool sender) => moduleProfiles.TryGetValue(module, out var pair) ? (sender ? pair.A : pair.B) : (sender ? ProfileA : ProfileB);
        internal FixtureAuthority Authority = null!; internal FixtureClock Clock = new(); internal FixtureAdapter Adapter = new(); internal FixtureCatalogue Catalogue = new();
        internal static async Task<Fixture> Create()
        {
            var f = new Fixture { Local = await LocalAccountDatabase.CreateAsync() };
            try
            {
                await using (var accounts = f.Local.Open())
                { var a = Account.Create(f.SubjectA, DateTimeOffset.UtcNow); var b = Account.Create(f.SubjectB, DateTimeOffset.UtcNow); f.A = a.Id; f.B = b.Id; accounts.Accounts.AddRange(a, b); await accounts.SaveChangesAsync(); f.Connection = accounts.Database.GetConnectionString()!; }
                f.Authority = new FixtureAuthority(f); await using var economy = f.Open(); await economy.Database.MigrateAsync(); return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }
        internal EconomyDbContext Open() => new(new DbContextOptionsBuilder<EconomyDbContext>().UseNpgsql(Connection, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy")).Options);
        internal async Task<T> With<T>(Func<Phase04FinancialStore, Task<T>> act) { await using var db = Open(); return await act(new Phase04FinancialStore(db, Authority, Clock)); }
        internal async Task With(Func<Phase04FinancialStore, Task> act) { await using var db = Open(); await act(new Phase04FinancialStore(db, Authority, Clock)); }
        internal ModuleSettlementRequest Request(string module, SettlementKind kind, bool reverse = false) => new(reverse ? SubjectB : SubjectA, ProfileFor(module, reverse), module, kind, kind == SettlementKind.Gift ? "fixture-gift" : "", kind == SettlementKind.Transfer ? 10 : 0, Guid.NewGuid());
        internal async Task Credit(Guid account, long coins) { await using var db = Open(); await new PostgresCoinWalletRepository(db).ExecuteCreditAsync(account, coins, CoinTransactionType.PurchaseCredit, "Nonproduction fixture", Guid.NewGuid().ToString(), "fixture", Clock.GetUtcNow()); }
        internal async Task<long> Balance(Guid account) { await using var db = Open(); return (await new PostgresCoinWalletRepository(db).GetByAccountIdAsync(account))?.Balance ?? 0; }
        internal async Task<long> Count(string table)
        {
            string query = table switch { "coin_settlements" => "SELECT count(*) FROM andril_economy.coin_settlements", "gift_transactions" => "SELECT count(*) FROM andril_economy.gift_transactions", "gift_delivery_outbox" => "SELECT count(*) FROM andril_economy.gift_delivery_outbox", "payment_events" => "SELECT count(*) FROM andril_economy.payment_events", "financial_reconciliation" => "SELECT count(*) FROM andril_economy.financial_reconciliation", _ => throw new InvalidOperationException() };
            await using var db = Open(); await using var tx = await db.Database.BeginTransactionAsync(); var sql = new FinanceSql(db); await sql.LockAccounts([A, B], default); return await sql.Scalar<long>(query, default);
        }
        internal Task<PurchaseReceipt> Buy(string product) => With(s => s.CreatePurchaseAsync(A, Guid.NewGuid(), product, Catalogue, Adapter));
        internal VerifiedPaymentEvent Event(PurchaseReceipt p) => new(Adapter.Provider, Guid.NewGuid().ToString(), p.Id.ToString(), p.Id, p.Account, p.Product, "USD", p.Product == "fixture-coins" ? 100 : PremiumReferenceCatalogue.Find(p.Product).UsdMinorUnits, PaymentOutcome.Successful, Clock.GetUtcNow().AddSeconds(-1), Clock.GetUtcNow().AddMonths(1));
        internal async Task Premium(string product) { var p = await Buy(product); Adapter.Event = Event(p); await With(s => s.AcceptProviderEventAsync("fixture", Adapter)); await With(s => s.FulfillAsync(A, p.Id)); }
        public ValueTask DisposeAsync() => Local.DisposeAsync();
    }
    // All authority/provider/billing adapters below are isolated TEST fixtures.
    // No real relationship, payment signature, proration or notification is asserted.
    internal sealed class FixtureAuthority(Fixture f) : IPhase04FinancialAuthority
    {
        internal string? Denial; internal bool Self, RevokeAtFinalCheck; internal long Limit = 100;
        public Task<SettlementPermission> BindSettlementAsync(ModuleSettlementRequest r, DbConnection c, DbTransaction t, CancellationToken token)
        { if (Denial is not null) throw new FinancialContractException(Denial); var reverse = r.Subject == f.SubjectB; if (r.Subject != f.SubjectA && !reverse) throw new FinancialContractException("subject"); return Task.FromResult(new SettlementPermission(reverse ? f.B : f.A, Self ? f.A : reverse ? f.A : f.B, f.ProfileFor(r.Module, !reverse), f.ProfileFor(r.Module, reverse), r.Kind == SettlementKind.Gift ? 10 : r.Amount, Limit)); }
        public Task RequireCurrentAsync(DbConnection c, DbTransaction t, CancellationToken token) { if (RevokeAtFinalCheck) throw new FinancialContractException("stale"); return Task.CompletedTask; }
        public Task RequirePurchaseAsync(Guid account, bool userInitiated, DbConnection c, DbTransaction t, CancellationToken token) { if (account != f.A && account != f.B) throw new FinancialContractException("owner"); return Task.CompletedTask; }
    }
    internal sealed class FixtureAdapter : IPhase04PaymentAdapter
    { public string Provider => "isolated-fixture"; internal VerifiedPaymentEvent? Event; public Task<VerifiedPaymentEvent> VerifyAsync(string e, CancellationToken token) => Task.FromResult(Event ?? throw new FinancialContractException("unverified")); }
    internal sealed class FixtureCatalogue : IApprovedFinancialCatalogue
    { public ApprovedProduct RequireProduct(string p) { if (p == "fixture-coins") return new(p, "USD", 100, 100, null, "nonproduction"); var plan = PremiumReferenceCatalogue.Find(p); return new(p, "USD", plan.UsdMinorUnits, 0, p, "M2-reference-test-only"); } }
    internal sealed class FixtureClock : TimeProvider
    { private DateTimeOffset now = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero); public override DateTimeOffset GetUtcNow() => now; internal void Advance(TimeSpan amount) => now += amount; }
    private sealed class FixtureBilling : IApprovedUpgradeBilling
    {
        internal int Credit = 50, Transitions;
        public Task<ApprovedUpgradeQuote> QuoteAsync(Guid a, string p, IReadOnlyList<PremiumCoverage> current, DateTimeOffset now, CancellationToken token) => Task.FromResult(new ApprovedUpgradeQuote(Guid.NewGuid(), a, p, Credit, now, now.AddMinutes(10), "fixture-no-production-formula", current.Select(c => c.Purchase).ToArray()));
        public Task RequireTransitionAsync(ApprovedUpgradeQuote q, VerifiedPaymentEvent p, CancellationToken token) { Interlocked.Increment(ref Transitions); return Task.CompletedTask; }
    }
    private sealed class FixtureRenewal : IApprovedRenewalEvidence
    { public Task RequireCancelledAsync(Guid account, Guid purchase, CancellationToken token) => Task.CompletedTask; }
    private sealed class FixtureConfirmedIdentity(ICurrentUser user) : IOnboardingIdentity
    { public bool IsConfirmedFor(Guid subject) => user.IsAuthenticated && user.UserId == subject; }
    private sealed class FixtureAccountResolver(Guid account) : IWalletAccountResolver
    { public Task<Guid> ResolveAccountIdAsync(CancellationToken cancellationToken = default) => Task.FromResult(account); }
}
