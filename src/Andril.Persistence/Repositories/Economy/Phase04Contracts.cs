using System.Data.Common;

namespace Andril.Persistence.Repositories.Economy;

internal sealed class FinancialContractException(string code) : Exception("Financial operation unavailable or denied.")
{ internal string Code { get; } = code; }
internal enum SettlementKind { Transfer, Gift }
internal enum GiftDeliveryState { Pending, Delivering, Delivered, RetryableFailure, ReconciliationRequired }
internal sealed record ModuleSettlementRequest(Guid Subject, Guid RecipientProfile, string Module,
    SettlementKind Kind, string Product, long Amount, Guid RequestKey);
internal sealed record SettlementPermission(Guid SenderAccount, Guid RecipientAccount, Guid SenderProfile,
    Guid RecipientProfile, long Coins, long ApprovedLimit);
internal sealed record SettlementReceipt(Guid Id, string Module, SettlementKind Kind, long Coins,
    DateTimeOffset AcceptedAt, GiftDeliveryState? DeliveryState = null);

// New technical contract only. No default live implementation. Implementers must acquire
// and retain ALL lifecycle, relationship, privacy/blocking, moderation and eligibility
// fences in this transaction, in a consistent order; read authoritative private identities,
// an approved catalogue/limit, and explicit per-module transfer authority. Receipt replay
// also requires current caller ownership. A positive stale snapshot is insufficient.
internal interface IPhase04FinancialAuthority
{
    Task<SettlementPermission> BindSettlementAsync(ModuleSettlementRequest request, DbConnection connection,
        DbTransaction transaction, CancellationToken token);
    Task RequireCurrentAsync(DbConnection connection, DbTransaction transaction, CancellationToken token);
    Task RequirePurchaseAsync(Guid account, bool userInitiated, DbConnection connection,
        DbTransaction transaction, CancellationToken token);
}

/// <summary>
/// Optional production relationship authority for virtual-gift recipients.
/// Implementations must check current module-scoped connection, visibility,
/// block and recipient standing using this transaction. Missing authority denies.
/// </summary>
internal interface IPhase04GiftRecipientAuthorization
{
    Task<bool> IsAuthorizedRecipientAsync(Guid subject, Guid senderProfile, Guid recipientProfile,
        string module, DbConnection connection, DbTransaction transaction, CancellationToken token);
}

internal enum PaymentOutcome { Pending, Successful, Failed, Cancelled, Refunded, Chargeback }
internal sealed record ApprovedProduct(string Id, string Currency, int MinorUnits, long Coins,
    string? PremiumPlan, string CatalogueVersion);
internal sealed record PurchaseReceipt(Guid Id, Guid Account, string Product, string Verification,
    string Fulfillment, DateTimeOffset CreatedAt);
// Only a trusted provider adapter creates verified events. Never bind this record from HTTP.
// Authenticity, environment, ownership and exact product/value binding are checked by the
// adapter and again against the durable purchase. Effective dates are provider-authoritative.
internal sealed record VerifiedPaymentEvent(string Provider, string EventId, string TransactionId, Guid Purchase,
    Guid Account, string Product, string Currency, int MinorUnits, PaymentOutcome Outcome,
    DateTimeOffset? EffectiveAt = null, DateTimeOffset? ExpiresAt = null);
internal interface IPhase04PaymentAdapter
{
    string Provider { get; }
    Task<VerifiedPaymentEvent> VerifyAsync(string opaqueEvidence, CancellationToken token);
}
internal interface IApprovedFinancialCatalogue
{
    ApprovedProduct RequireProduct(string id);
}
internal sealed record PremiumCoverage(Guid Purchase, string Coverage, DateTimeOffset EffectiveAt,
    DateTimeOffset ExpiresAt, bool RenewalCancelled, bool Revoked);
internal sealed record ApprovedUpgradeQuote(Guid Id, Guid Account, string FullPlan, int CreditMinorUnits,
    DateTimeOffset CalculatedAt, DateTimeOffset ExpiresAt, string BillingVersion,
    IReadOnlyList<Guid> ReplacedPurchases);
internal interface IApprovedUpgradeBilling
{
    Task<ApprovedUpgradeQuote> QuoteAsync(Guid account, string fullPlan, IReadOnlyList<PremiumCoverage> current,
        DateTimeOffset now, CancellationToken token);
    // Must verify provider-supported stop-renewal and durable replacement. Not a local promise.
    Task RequireTransitionAsync(ApprovedUpgradeQuote quote, VerifiedPaymentEvent payment, CancellationToken token);
}
