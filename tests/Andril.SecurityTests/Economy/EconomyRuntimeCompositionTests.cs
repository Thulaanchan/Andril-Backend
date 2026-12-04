using Andril.API.Extensions;
using Andril.API.Integrations.Payments;
using Andril.Economy.Premium;
using Andril.Economy.Wallet;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Andril.Shared.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Economy;

public sealed class EconomyRuntimeCompositionTests
{
    [Fact]
    public void OptInEconomyRuntime_RemainsDisabledByDefault()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection([]).Build();

        services.AddVerifiedEconomyRuntime(config, isDevelopment: false);

        var checker = services.BuildServiceProvider().GetRequiredService<IServiceProviderIsService>();
        Assert.False(checker.IsService(typeof(IEntitlementService)));
        Assert.False(checker.IsService(typeof(IPhase04FinancialAuthority)));
        Assert.False(checker.IsService(typeof(IPhase04PaymentAdapter)));
        Assert.False(checker.IsService(typeof(EconomyDbContext)));
    }

    [Fact]
    public async Task FailClosedPhase04PaymentAdapter_AlwaysThrowsPspProviderContract()
    {
        var adapter = new FailClosedPhase04PaymentAdapter();
        Assert.Equal("unconfigured", adapter.Provider);

        var ex = await Assert.ThrowsAsync<FinancialContractException>(() =>
            adapter.VerifyAsync("opaque-webhook-or-receipt", CancellationToken.None));
        Assert.Equal("psp_provider_contract", ex.Code);
    }

    [Fact]
    public async Task PaymentProviderReadinessInspector_AndRouter_FailClosedWithoutConfiguredCredentialsAndRedactSecrets()
    {
        var emptyConfig = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
        var emptyReport = PaymentProviderReadinessInspector.Inspect(emptyConfig);
        Assert.False(emptyReport.AnyProviderReady);
        Assert.Equal(3, emptyReport.Providers.Count);
        Assert.All(emptyReport.Providers, p => Assert.False(p.CredentialsConfigured));

        var router = new ConfiguredPhase04PaymentRouter([], emptyConfig);
        Assert.Equal("unconfigured", router.Provider);
        var ex = await Assert.ThrowsAsync<FinancialContractException>(() =>
            router.VerifyAsync("signed-payload", CancellationToken.None));
        Assert.Equal("psp_provider_contract", ex.Code);

        var options = new PaymentProviderOptions
        {
            Stripe = new() { Enabled = true, WebhookSigningSecret = "secret_value_redacted", ApiKey = "sk_live_redacted" }
        };
        var text = options.ToString();
        Assert.DoesNotContain("secret_value_redacted", text);
        Assert.DoesNotContain("sk_live_redacted", text);
        Assert.Contains("StripeConfigured=True", text);
    }

    [Fact]
    public async Task EntitlementService_WithAccountResolver_UsesCanonicalAccountNotSupabaseSubject()
    {
        var subjectId = Guid.NewGuid();
        var canonicalAccountId = Guid.NewGuid();
        var repo = new InMemoryEntitlementRepo();
        await repo.UpsertAsync(CreateActiveAnnual(canonicalAccountId, DateTimeOffset.UtcNow.AddDays(30)));

        var service = new EntitlementService(
            new FakeUser(subjectId, true),
            repo,
            TimeProvider.System,
            new FixedAccountResolver(canonicalAccountId));

        var dto = await service.GetMyEntitlementAsync();

        Assert.Equal(canonicalAccountId, dto.AccountId);
        Assert.Equal(SubscriptionTier.PremiumAnnual, dto.Tier);
        Assert.True(dto.IsPremium);
        Assert.True(dto.IsActive);
        Assert.Equal("stripe", dto.Provider);
    }

    [Fact]
    public async Task EntitlementService_WithAccountResolver_RejectsEmptyCanonicalAccount()
    {
        var service = new EntitlementService(
            new FakeUser(Guid.NewGuid(), true),
            new InMemoryEntitlementRepo(),
            TimeProvider.System,
            new FixedAccountResolver(Guid.Empty));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetMyEntitlementAsync());
    }

    private static EntitlementRecord CreateActiveAnnual(Guid accountId, DateTimeOffset expiresAt)
    {
        var record = EntitlementRecord.CreateDefault(accountId, DateTimeOffset.UtcNow);
        record.ActivateSubscription(SubscriptionTier.PremiumAnnual, expiresAt, "stripe", "sub_123", DateTimeOffset.UtcNow);
        return record;
    }

    private sealed class FakeUser(Guid id, bool authed) : ICurrentUser
    {
        public bool IsAuthenticated => authed;
        public Guid? UserId => id;
    }

    private sealed class FixedAccountResolver(Guid accountId) : IWalletAccountResolver
    {
        public Task<Guid> ResolveAccountIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(accountId);
    }

    private sealed class InMemoryEntitlementRepo : IEntitlementRepository
    {
        private readonly Dictionary<Guid, EntitlementRecord> _rows = [];

        public Task<EntitlementRecord?> GetByAccountIdAsync(Guid accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_rows.GetValueOrDefault(accountId));

        public Task<EntitlementRecord> UpsertAsync(EntitlementRecord record, CancellationToken cancellationToken = default)
        {
            _rows[record.AccountId] = record;
            return Task.FromResult(record);
        }
    }
}
