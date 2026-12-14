using System.Text.Json;
using Andril.API.Extensions;
using Andril.Persistence.Repositories.Economy;
using Xunit;

namespace Andril.SecurityTests.Economy;

public sealed class GiftSettlementWireContractTests
{
    [Theory]
    [InlineData(0, "pending")]
    [InlineData(1, "delivering")]
    [InlineData(2, "delivered")]
    [InlineData(3, "retryable_failure")]
    [InlineData(4, "reconciliation_required")]
    public void ReceiptSerializesCanonicalDeliveryStates(int state, string expected)
    {
        var receipt = new SettlementReceipt(Guid.NewGuid(), "social", SettlementKind.Gift,
            17, DateTimeOffset.Parse("2026-12-09T08:00:00Z"), (GiftDeliveryState)state);
        var response = FinancialSettlementResponse.FromReceipt(receipt);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(expected, json.RootElement.GetProperty("deliveryState").GetString());
        Assert.Equal(receipt.Id, json.RootElement.GetProperty("id").GetGuid());
        Assert.Equal("Gift", json.RootElement.GetProperty("kind").GetString());
        Assert.Equal(17, json.RootElement.GetProperty("coins").GetInt64());
        Assert.Equal(receipt.AcceptedAt, json.RootElement.GetProperty("acceptedAt").GetDateTimeOffset());
    }

    [Fact]
    public void TransferPreservesAbsentGiftDeliveryState()
    {
        var receipt = new SettlementReceipt(Guid.NewGuid(), "hobbies", SettlementKind.Transfer, 5, DateTimeOffset.UtcNow);
        var response = FinancialSettlementResponse.FromReceipt(receipt);
        Assert.Null(response.DeliveryState);
        Assert.Equal("Transfer", response.Kind);
    }

    [Fact]
    public void UnknownDeliveryStateCannotSilentlyBecomeANewWireValue()
    {
        var receipt = new SettlementReceipt(Guid.NewGuid(), "social", SettlementKind.Gift,
            17, DateTimeOffset.UtcNow, (GiftDeliveryState)999);
        Assert.Throws<ArgumentOutOfRangeException>(() => FinancialSettlementResponse.FromReceipt(receipt));
    }
}