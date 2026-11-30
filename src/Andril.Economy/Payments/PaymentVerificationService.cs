namespace Andril.Economy.Payments;

public interface IPaymentVerificationService
{
    Task<PaymentVerificationResult> VerifyPurchaseAsync(PaymentVerificationCommand command, CancellationToken cancellationToken = default);
    Task<RefundVerificationResult> ProcessRefundAsync(RefundVerificationCommand command, CancellationToken cancellationToken = default);
}
// Compatibility boundary: no provider is configured here. Isolated test adapters must
// be explicitly composed with the durable Phase04 purchase coordinator, never selected
// using a client-supplied provider string. No simulated success is registered in runtime.
public sealed class PaymentVerificationService : IPaymentVerificationService
{
    public PaymentVerificationService(Wallet.ICoinWalletService walletService, Premium.IEntitlementService entitlementService, TimeProvider clock)
    { ArgumentNullException.ThrowIfNull(walletService); ArgumentNullException.ThrowIfNull(entitlementService); ArgumentNullException.ThrowIfNull(clock); }
    public Task<PaymentVerificationResult> VerifyPurchaseAsync(PaymentVerificationCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command); cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new PaymentVerificationResult(false, null, "unconfigured", "Unsupported or unconfigured payment provider; authoritative verification is not configured.", null));
    }
    public Task<RefundVerificationResult> ProcessRefundAsync(RefundVerificationCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command); cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new RefundVerificationResult(false, command.TransactionId, "unconfigured", "Authoritative refund verification is not configured.", null));
    }
}
