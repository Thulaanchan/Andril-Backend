using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Andril.Common.Accounts;
using Andril.Economy.VirtualGifts;
using Andril.Economy.Wallet;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Economy;

// Explicit opt-in only; not registered by AddEconomy or shared Program.
internal sealed partial class Phase04FinancialStore(EconomyDbContext db,
    IPhase04FinancialAuthority authority, TimeProvider clock)
{
    private readonly FinanceSql sql = new(db);
    private static string Intent<T>(T value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));
    private async Task<T> Run<T>(Guid[] accounts, Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        if (db.Database.CurrentTransaction is not null) throw new FinancialContractException("nested_transaction");
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            if (accounts.Length > 0)
            {
                foreach (var account in accounts.Distinct().Order())
                    await authority.RequirePurchaseAsync(account, false, sql.Connection, sql.Transaction, token);
                await sql.LockAccounts(accounts, token);
            }
            var value = await action(token);
            await authority.RequireCurrentAsync(sql.Connection, sql.Transaction, token);
            await tx.CommitAsync(token); return value;
        }
        catch (Exception e) when (e is DbException or DbUpdateException or TimeoutException
            || e is InvalidOperationException {InnerException:DbException or TimeoutException}) { throw new AccountStoreUnavailableException(); }
    }
    internal Task<SettlementReceipt> SettleAsync(ModuleSettlementRequest request, CancellationToken token = default)
    {
        if (request.Subject == Guid.Empty || request.RecipientProfile == Guid.Empty || request.RequestKey == Guid.Empty
            || request.Module is not ("learning" or "hobbies" or "social") || !Enum.IsDefined(request.Kind)
            || request.Product.Length > 64 || (request.Kind == SettlementKind.Transfer ? request.Amount <= 0 || request.Product != "" : request.Amount != 0 || string.IsNullOrWhiteSpace(request.Product)))
            throw new FinancialContractException("request");
        return Run([], async ct =>
        {
            var p = await authority.BindSettlementAsync(request, sql.Connection, sql.Transaction, ct);
            if (p.SenderAccount == Guid.Empty || p.RecipientAccount == Guid.Empty || p.SenderAccount == p.RecipientAccount
                || p.SenderProfile == Guid.Empty || p.RecipientProfile != request.RecipientProfile || p.SenderProfile == p.RecipientProfile
                || p.Coins <= 0 || p.ApprovedLimit <= 0 || p.Coins > p.ApprovedLimit
                || (request.Kind == SettlementKind.Transfer && p.Coins != request.Amount)) throw new FinancialContractException("permission");
            await sql.LockAccounts([p.SenderAccount, p.RecipientAccount], ct);
            await authority.RequireCurrentAsync(sql.Connection, sql.Transaction, ct);
            var hash = Intent(request);
            var existing = await sql.Read("""
                SELECT s.id,s.module,s.kind,s.coins,s.created_at,s.intent,d.state
                FROM andril_economy.coin_settlements s
                LEFT JOIN andril_economy.gift_delivery_outbox d ON d.settlement_id = s.id
                WHERE s.sender_account=@p0 AND s.kind=@p1 AND s.request_key=@p2
                """,
                r => (Receipt: new SettlementReceipt(r.GetGuid(0), r.GetString(1), Enum.Parse<SettlementKind>(r.GetString(2)),
                    r.GetInt64(3), r.GetFieldValue<DateTimeOffset>(4), r.IsDBNull(6)
                        ? (request.Kind == SettlementKind.Gift ? GiftDeliveryState.ReconciliationRequired : null)
                        : ParseGiftDeliveryState(r.GetString(6))), Hash: r.GetString(5)),
                ct, p.SenderAccount, request.Kind.ToString(), request.RequestKey);
            if (existing.Count > 0) { if (existing[0].Hash != hash) throw new FinancialContractException("idempotency_conflict"); return existing[0].Receipt; }
            var now = clock.GetUtcNow(); var id = Guid.NewGuid();
            var wallet = new PostgresCoinWalletRepository(db);
            await wallet.EnsureWallet(p.SenderAccount, now, ct);
            var sender = await sql.Balance(p.SenderAccount, ct);
            if (sender < p.Coins) throw new InsufficientCoinBalanceException("Insufficient coin balance.");
            var senderAfter = sender - p.Coins;
            await sql.WriteBalance(p.SenderAccount, senderAfter, now, ct);
            var debit = request.Kind == SettlementKind.Gift ? CoinTransactionType.VirtualGiftSentDebit : CoinTransactionType.TransferDebit;
            await PostgresCoinWalletRepository.InsertLedger(sql, CoinTransactionRecord.Create(p.SenderAccount, -p.Coins, senderAfter, debit, request.Kind.ToString(), "p4_out_" + id.ToString("N"), id.ToString("D"), now), ct);
            if (request.Kind == SettlementKind.Transfer)
            {
                await wallet.EnsureWallet(p.RecipientAccount, now, ct);
                var recipient = await sql.Balance(p.RecipientAccount, ct);
                var recipientAfter = checked(recipient + p.Coins);
                await sql.WriteBalance(p.RecipientAccount, recipientAfter, now, ct);
                await PostgresCoinWalletRepository.InsertLedger(sql, CoinTransactionRecord.Create(p.RecipientAccount, p.Coins, recipientAfter, CoinTransactionType.TransferCredit, request.Kind.ToString(), "p4_in_" + id.ToString("N"), id.ToString("D"), now), ct);
            }
            await sql.Execute("INSERT INTO andril_economy.coin_settlements(id,sender_account,recipient_account,sender_profile,recipient_profile,module,kind,product,coins,request_key,intent,created_at) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11)", ct,
                id, p.SenderAccount, p.RecipientAccount, p.SenderProfile, p.RecipientProfile, request.Module, request.Kind.ToString(), request.Product, p.Coins, request.RequestKey, hash, now);
            if (request.Kind == SettlementKind.Gift)
            {
                await sql.Execute("INSERT INTO andril_economy.gift_transactions(id,sender_account_id,recipient_account_id,gift_id,coin_cost,module,message,idempotency_key,created_at_utc) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,NULL,@p6,@p7)", ct, id, p.SenderAccount, p.RecipientAccount, request.Product, p.Coins, request.Module, "p4_gift_" + request.RequestKey.ToString("N"), now);
                await sql.Execute("""
                    INSERT INTO andril_economy.gift_delivery_outbox(
                        settlement_id,sender_account_id,recipient_account_id,recipient_profile_id,module,gift_id,state,attempt_count,created_at_utc,updated_at_utc)
                    VALUES(@p0,@p1,@p2,@p3,@p4,@p5,'pending',0,@p6,@p6)
                    """, ct, id, p.SenderAccount, p.RecipientAccount, p.RecipientProfile, request.Module, request.Product, now);
            }
            return new SettlementReceipt(id, request.Module, request.Kind, p.Coins, now,
                request.Kind == SettlementKind.Gift ? GiftDeliveryState.Pending : null);
        }, token);
    }
    internal Task<IReadOnlyList<ModuleFinancialHistory>> ReadModuleHistoryAsync(Guid account, string module, int limit = 20, int offset = 0, CancellationToken token = default)
    {
        if (account == Guid.Empty || module is not ("learning" or "hobbies" or "social") || limit < 1 || limit > 100 || offset < 0) throw new FinancialContractException("history");
        return Run<IReadOnlyList<ModuleFinancialHistory>>([account], async ct =>
        {
            await authority.RequirePurchaseAsync(account, false, sql.Connection, sql.Transaction, ct);
            return await sql.Read("""
                SELECT s.id,s.kind,s.coins,s.sender_account=@p0,s.sender_profile,s.recipient_profile,s.created_at,d.state
                FROM andril_economy.coin_settlements s
                LEFT JOIN andril_economy.gift_delivery_outbox d ON d.settlement_id = s.id
                WHERE (s.sender_account=@p0 OR s.recipient_account=@p0) AND s.module=@p1
                ORDER BY s.created_at DESC,s.id DESC LIMIT @p2 OFFSET @p3
                """,
                r => new ModuleFinancialHistory(r.GetGuid(0), module, r.GetString(1), r.GetInt64(2), r.GetBoolean(3),
                    r.GetGuid(4), r.GetGuid(5), r.GetFieldValue<DateTimeOffset>(6), r.IsDBNull(7)
                        ? (r.GetString(1) == "Gift" ? "reconciliation_required" : null) : r.GetString(7)),
                ct, account, module, limit, offset);
        }, token);
    }
    private Task Reconcile(Guid account, Guid reference, string reason, CancellationToken token)
        => sql.Execute("INSERT INTO andril_economy.financial_reconciliation(id,account_id,reference,reason,created_at) VALUES(@p0,@p1,@p2,@p3,@p4) ON CONFLICT(account_id,reference,reason) DO NOTHING", token, Guid.NewGuid(), account, reference, reason, clock.GetUtcNow());

    private static GiftDeliveryState ParseGiftDeliveryState(string state) => state switch
    {
        "pending" => GiftDeliveryState.Pending,
        "delivering" => GiftDeliveryState.Delivering,
        "delivered" => GiftDeliveryState.Delivered,
        "retryable_failure" => GiftDeliveryState.RetryableFailure,
        "reconciliation_required" => GiftDeliveryState.ReconciliationRequired,
        _ => GiftDeliveryState.ReconciliationRequired
    };

    internal Task<IReadOnlyList<FinancialReconciliationEntry>> ReadReconciliationAsync(Guid account, int limit = 20, int offset = 0, CancellationToken token = default)
    {
        if (account == Guid.Empty || limit < 1 || limit > 100 || offset < 0)
            throw new FinancialContractException("history");
        return Run<IReadOnlyList<FinancialReconciliationEntry>>([account], async ct =>
        {
            await authority.RequirePurchaseAsync(account, false, sql.Connection, sql.Transaction, ct);
            return await sql.Read(
                "SELECT id,reference,reason,created_at FROM andril_economy.financial_reconciliation WHERE account_id=@p0 ORDER BY created_at DESC,id DESC LIMIT @p1 OFFSET @p2",
                r => new FinancialReconciliationEntry(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetFieldValue<DateTimeOffset>(3)),
                ct, account, limit, offset);
        }, token);
    }
}
internal sealed record FinancialReconciliationEntry(Guid Id, Guid ReferenceId, string Reason, DateTimeOffset CreatedAt);
internal sealed record ModuleFinancialHistory(Guid Id, string Module, string Kind, long Coins, bool Sent,
    Guid SenderProfile, Guid RecipientProfile, DateTimeOffset At, string? DeliveryState);
