using System.Data;
using System.Data.Common;
using Andril.Common.Accounts;
using Andril.Economy.Wallet;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Economy;

public sealed class PostgresCoinWalletRepository(EconomyDbContext db) : ICoinWalletRepository
{
    public async Task<CoinWallet?> GetByAccountIdAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (accountId == Guid.Empty) throw new InvalidCoinOperationException("An account is required.");
        try { return await db.CoinWallets.AsNoTracking().SingleOrDefaultAsync(x => x.AccountId == accountId, cancellationToken); }
        catch (Exception e) when (e is DbException or TimeoutException) { throw new AccountStoreUnavailableException(); }
    }
    public async Task<CoinWallet> CreateWalletAsync(Guid accountId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var wallet = CoinWallet.Create(accountId, now);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await new FinanceSql(db).LockAccounts([accountId], cancellationToken);
            await EnsureWallet(accountId, now, cancellationToken);
            var result = await db.CoinWallets.AsNoTracking().SingleAsync(x => x.AccountId == accountId, cancellationToken);
            await tx.CommitAsync(cancellationToken); return result;
        }
        catch (Exception e) when (e is DbException or DbUpdateException or TimeoutException) { throw new AccountStoreUnavailableException(); }
    }
    public Task<CoinTransactionRecord?> FindTransactionByIdempotencyKeyAsync(Guid accountId, string key, CancellationToken cancellationToken = default)
        => db.CoinTransactions.AsNoTracking().SingleOrDefaultAsync(x => x.AccountId == accountId && x.IdempotencyKey == key, cancellationToken);
    public Task<CoinTransactionReceipt> ExecuteCreditAsync(Guid accountId, long amount, CoinTransactionType type, string reason, string idempotencyKey, string? referenceId, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Mutate(accountId, amount, true, type, reason, idempotencyKey, referenceId, now, cancellationToken);
    public Task<CoinTransactionReceipt> ExecuteDebitAsync(Guid accountId, long amount, CoinTransactionType type, string reason, string idempotencyKey, string? referenceId, DateTimeOffset now, CancellationToken cancellationToken = default)
        => Mutate(accountId, amount, false, type, reason, idempotencyKey, referenceId, now, cancellationToken);
    // Legacy account-only transfer has no module/relationship/limit contract. The gated
    // Phase04 settlement path is the sole PostgreSQL two-party implementation.
    public Task<CoinTransactionReceipt> ExecuteTransferAsync(Guid senderAccountId, Guid recipientAccountId, long amount, string idempotencyKey, string? note, DateTimeOffset now, CancellationToken cancellationToken = default)
        => throw new InvalidCoinOperationException("An approved module transfer contract is required.");
    private async Task<CoinTransactionReceipt> Mutate(Guid account, long amount, bool credit, CoinTransactionType type, string reason, string key, string? reference, DateTimeOffset now, CancellationToken token)
    {
        if (account == Guid.Empty || amount <= 0 || !Enum.IsDefined(type) || string.IsNullOrWhiteSpace(key) || key.Length > 128 || key != key.Trim()
            || string.IsNullOrWhiteSpace(reason) || reason.Length > 256 || reference?.Length > 128)
            throw new InvalidCoinOperationException("Invalid financial command.");
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            await new FinanceSql(db).LockAccounts([account], token);
            var existing = await FindTransactionByIdempotencyKeyAsync(account, key, token);
            var signed = credit ? amount : -amount;
            if (existing is not null)
            {
                if (existing.Amount != signed || existing.Type != type || existing.Reason != reason.Trim() || existing.ReferenceId != reference?.Trim())
                    throw new InvalidCoinOperationException("Idempotency key conflicts with an earlier command.");
                await tx.CommitAsync(token); return Receipt(existing);
            }
            await EnsureWallet(account, now, token);
            var sql = new FinanceSql(db);
            var balance = await sql.Balance(account, token);
            long result;
            if (credit) result = checked(balance + amount);
            else { if (balance < amount) throw new InsufficientCoinBalanceException("Insufficient coin balance."); result = balance - amount; }
            await sql.WriteBalance(account, result, now, token);
            var entry = CoinTransactionRecord.Create(account, signed, result, type, reason, key, reference, now);
            await InsertLedger(sql, entry, token);
            await tx.CommitAsync(token); return Receipt(entry);
        }
        catch (Exception e) when (e is DbException or DbUpdateException or TimeoutException) { throw new AccountStoreUnavailableException(); }
    }
    internal Task EnsureWallet(Guid account, DateTimeOffset now, CancellationToken token)
        => new FinanceSql(db).Execute("INSERT INTO andril_economy.coin_wallets(account_id,balance,concurrency_version,created_at_utc,updated_at_utc) VALUES(@p0,0,1,@p1,@p1) ON CONFLICT(account_id) DO NOTHING", token, account, now);
    internal static Task InsertLedger(FinanceSql sql, CoinTransactionRecord r, CancellationToken token)
        => sql.Execute("INSERT INTO andril_economy.coin_transactions(id,account_id,amount,balance_after,type,reason,idempotency_key,reference_id,created_at_utc) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8)", token, r.Id, r.AccountId, r.Amount, r.BalanceAfter, (int)r.Type, r.Reason, r.IdempotencyKey, r.ReferenceId, r.CreatedAtUtc);
    public async Task<IReadOnlyList<CoinTransactionReceipt>> GetHistoryAsync(Guid accountId, int limit, int offset, CancellationToken cancellationToken = default)
    {
        if (accountId == Guid.Empty || limit < 1 || limit > 100 || offset < 0) throw new InvalidCoinOperationException("Invalid history query.");
        try
        {
            var rows = await db.CoinTransactions.AsNoTracking().Where(x => x.AccountId == accountId).OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id).Skip(offset).Take(limit).ToListAsync(cancellationToken);
            // Legacy references/reasons may contain private counterparty account IDs. The
            // public main-account projection returns a category and opaque entry ID only.
            return rows.Select(r => Receipt(r) with { Reason = r.Type.ToString(), ReferenceId = null }).ToArray();
        }
        catch (Exception e) when (e is DbException or TimeoutException) { throw new AccountStoreUnavailableException(); }
    }
    private static CoinTransactionReceipt Receipt(CoinTransactionRecord r) => new(r.Id, r.AccountId, r.Amount, r.BalanceAfter, r.Type, r.Reason, r.IdempotencyKey, r.ReferenceId, r.CreatedAtUtc);
}
