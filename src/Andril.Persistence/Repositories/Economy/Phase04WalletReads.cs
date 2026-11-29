using Andril.Economy.Wallet;
using Andril.Economy.Premium;
namespace Andril.Persistence.Repositories.Economy;

internal sealed partial class Phase04FinancialStore
{
    internal Task<IReadOnlyList<PremiumReferencePlan>> ReadPremiumReferenceCatalogueAsync(Guid account, CancellationToken token = default)
        => Run([account], _ => Task.FromResult(PremiumReferenceCatalogue.Plans), token);
    internal Task<FinancialBalance> ReadWalletAsync(Guid account, CancellationToken token = default)
        => Run([account], async ct => { var wallet = await new PostgresCoinWalletRepository(db).GetByAccountIdAsync(account, ct); return new FinancialBalance(wallet?.Balance ?? 0); }, token);
    internal Task<IReadOnlyList<CoinTransactionReceipt>> ReadFinancialHistoryAsync(Guid account, int limit = 20, int offset = 0, CancellationToken token = default)
        => Run([account], ct => new PostgresCoinWalletRepository(db).GetHistoryAsync(account, limit, offset, ct), token);
}
internal sealed record FinancialBalance(long Coins);
