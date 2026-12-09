using System;
using System.Threading.Tasks;
using Andril.Persistence.Repositories.Economy;
using Xunit;

namespace Andril.UnitTests.Economy;

public sealed class DevelopmentMockPaymentAdapterTests
{
    [Fact]
    public void NonDevelopmentEnvironmentThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() => new DevelopmentMockPaymentAdapter(isDevelopment: false));
    }

    [Theory]
    [InlineData("Successful")]
    [InlineData("Pending")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    [InlineData("Refunded")]
    [InlineData("Chargeback")]
    public async Task VerifyAsyncAcceptsAllApprovedPaymentOutcomes(string outcomeName)
    {
        var outcome = Enum.Parse<PaymentOutcome>(outcomeName);
        var adapter = new DevelopmentMockPaymentAdapter(isDevelopment: true);
        var purchaseId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var evidence = DevelopmentMockPaymentAdapter.CreateSimulatedEvidence(
            purchaseId: purchaseId,
            accountId: accountId,
            product: "ANDRIL-LEARNING-MONTHLY",
            currency: "USD",
            minorUnits: 149,
            outcome: outcome,
            effectiveAt: now,
            expiresAt: now.AddMonths(1)
        );

        var verified = await adapter.VerifyAsync(evidence, default);

        Assert.Equal(DevelopmentMockPaymentAdapter.MockProviderName, verified.Provider);
        Assert.Equal(purchaseId, verified.Purchase);
        Assert.Equal(accountId, verified.Account);
        Assert.Equal("ANDRIL-LEARNING-MONTHLY", verified.Product);
        Assert.Equal("USD", verified.Currency);
        Assert.Equal(149, verified.MinorUnits);
        Assert.Equal(outcome, verified.Outcome);
        Assert.Equal(now, verified.EffectiveAt);
        Assert.Equal(now.AddMonths(1), verified.ExpiresAt);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("not-json")]
    [InlineData("{}")]
    [InlineData("{\"outcome\":\"InvalidOutcome\"}")]
    [InlineData("{\"purchaseId\":\"00000000-0000-0000-0000-000000000000\"}")]
    public async Task VerifyAsyncRejectsMalformedOrIncompleteEvidence(string invalidEvidence)
    {
        var adapter = new DevelopmentMockPaymentAdapter(isDevelopment: true);
        await Assert.ThrowsAsync<FinancialContractException>(
            () => adapter.VerifyAsync(invalidEvidence, default));
    }
}
