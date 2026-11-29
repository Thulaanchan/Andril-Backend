using Andril.Economy.Wallet;
using Andril.Shared.Authentication;

namespace Andril.Economy.VirtualGifts;

public interface IVirtualGiftService
{
    IReadOnlyList<VirtualGift> GetCatalog();
    Task<GiftTransactionReceipt> SendGiftAsync(SendVirtualGiftRequest request, CancellationToken cancellationToken = default);
}

public sealed class VirtualGiftService(
    ICurrentUser currentUser,
    IVirtualGiftCatalog catalog,
    ICoinWalletService walletService,
    TimeProvider clock)
    : IVirtualGiftService
{
    public IReadOnlyList<VirtualGift> GetCatalog() => catalog.GetAllActiveGifts();

    public async Task<GiftTransactionReceipt> SendGiftAsync(SendVirtualGiftRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(walletService);
        ArgumentNullException.ThrowIfNull(clock);

        if (!currentUser.IsAuthenticated || currentUser.UserId is not Guid senderId || senderId == Guid.Empty)
            throw new InvalidGiftOperationException("Authenticated user identity required.");

        if (request.RecipientAccountId == Guid.Empty)
            throw new InvalidGiftOperationException("Recipient account identifier cannot be empty.");

        if (senderId == request.RecipientAccountId)
            throw new InvalidGiftOperationException("Sending gifts to oneself is not permitted.");

        // No module authority/catalogue approval is established by this legacy API.
        // The transaction-bound Phase04 coordinator replaces debit-only settlement.
        await Task.CompletedTask;
        throw new InvalidGiftOperationException("An approved module financial contract is required.");
    }
}
