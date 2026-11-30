using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Andril.Persistence.Repositories.Economy;

/// <summary>
/// Development-only mock payment adapter simulating provider interactions (P22, P46).
/// Strictly gated to development/testing environments; fails closed in production.
/// </summary>
internal sealed class DevelopmentMockPaymentAdapter : IPhase04PaymentAdapter
{
    public const string MockProviderName = "development-mock";
    private readonly bool isDevelopment;

    public string Provider => MockProviderName;

    public DevelopmentMockPaymentAdapter(bool isDevelopment)
    {
        if (!isDevelopment)
            throw new InvalidOperationException("DevelopmentMockPaymentAdapter is strictly prohibited in non-development environments.");
        this.isDevelopment = isDevelopment;
    }

    public Task<VerifiedPaymentEvent> VerifyAsync(string opaqueEvidence, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!isDevelopment)
            throw new FinancialContractException("unverified");

        if (string.IsNullOrWhiteSpace(opaqueEvidence))
            throw new FinancialContractException("unverified");

        try
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };
            var payload = JsonSerializer.Deserialize<MockEvidencePayload>(opaqueEvidence, options);

            if (payload is null
                || string.IsNullOrWhiteSpace(payload.EventId)
                || string.IsNullOrWhiteSpace(payload.TransactionId)
                || payload.PurchaseId is null || payload.PurchaseId == Guid.Empty
                || payload.AccountId is null || payload.AccountId == Guid.Empty
                || string.IsNullOrWhiteSpace(payload.Product)
                || string.IsNullOrWhiteSpace(payload.Currency)
                || payload.MinorUnits is null || payload.MinorUnits <= 0
                || string.IsNullOrWhiteSpace(payload.Outcome)
                || !Enum.TryParse<PaymentOutcome>(payload.Outcome, ignoreCase: true, out var outcome))
            {
                throw new FinancialContractException("unverified");
            }

            var verifiedEvent = new VerifiedPaymentEvent(
                Provider: MockProviderName,
                EventId: payload.EventId.Trim(),
                TransactionId: payload.TransactionId.Trim(),
                Purchase: payload.PurchaseId.Value,
                Account: payload.AccountId.Value,
                Product: payload.Product.Trim(),
                Currency: payload.Currency.Trim().ToUpperInvariant(),
                MinorUnits: payload.MinorUnits.Value,
                Outcome: outcome,
                EffectiveAt: payload.EffectiveAt,
                ExpiresAt: payload.ExpiresAt
            );

            return Task.FromResult(verifiedEvent);
        }
        catch (JsonException)
        {
            throw new FinancialContractException("unverified");
        }
    }

    /// <summary>
    /// Generates valid synthetic payment evidence for simulated development workflows.
    /// </summary>
    public static string CreateSimulatedEvidence(
        Guid purchaseId,
        Guid accountId,
        string product,
        string currency,
        int minorUnits,
        PaymentOutcome outcome,
        string? eventId = null,
        string? transactionId = null,
        DateTimeOffset? effectiveAt = null,
        DateTimeOffset? expiresAt = null)
    {
        var payload = new MockEvidencePayload
        {
            EventId = eventId ?? ("evt_" + Guid.NewGuid().ToString("N")),
            TransactionId = transactionId ?? ("txn_" + Guid.NewGuid().ToString("N")),
            PurchaseId = purchaseId,
            AccountId = accountId,
            Product = product,
            Currency = currency,
            MinorUnits = minorUnits,
            Outcome = outcome.ToString(),
            EffectiveAt = effectiveAt,
            ExpiresAt = expiresAt
        };

        return JsonSerializer.Serialize(payload);
    }

    private sealed class MockEvidencePayload
    {
        [JsonPropertyName("eventId")]
        public string? EventId { get; set; }

        [JsonPropertyName("transactionId")]
        public string? TransactionId { get; set; }

        [JsonPropertyName("purchaseId")]
        public Guid? PurchaseId { get; set; }

        [JsonPropertyName("accountId")]
        public Guid? AccountId { get; set; }

        [JsonPropertyName("product")]
        public string? Product { get; set; }

        [JsonPropertyName("currency")]
        public string? Currency { get; set; }

        [JsonPropertyName("minorUnits")]
        public int? MinorUnits { get; set; }

        [JsonPropertyName("outcome")]
        public string? Outcome { get; set; }

        [JsonPropertyName("effectiveAt")]
        public DateTimeOffset? EffectiveAt { get; set; }

        [JsonPropertyName("expiresAt")]
        public DateTimeOffset? ExpiresAt { get; set; }
    }
}
