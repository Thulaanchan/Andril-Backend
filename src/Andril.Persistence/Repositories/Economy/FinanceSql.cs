using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Andril.Persistence.DbContexts;
namespace Andril.Persistence.Repositories.Economy;

internal sealed class FinanceSql(EconomyDbContext db)
{
    internal EconomyDbContext Db => db;
    internal DbConnection Connection => db.Database.GetDbConnection();
    internal DbTransaction Transaction => db.Database.CurrentTransaction!.GetDbTransaction();
    internal async Task<int> Execute(string sql, CancellationToken token, params object?[] values)
    {
        await using var command = Command(sql, values);
        return await command.ExecuteNonQueryAsync(token);
    }
    internal async Task<T?> Scalar<T>(string sql, CancellationToken token, params object?[] values)
    {
        await using var command = Command(sql, values);
        var value = await command.ExecuteScalarAsync(token);
        return value is null or DBNull ? default : (T)value;
    }
    internal async Task<List<T>> Read<T>(string sql, Func<DbDataReader, T> map, CancellationToken token, params object?[] values)
    {
        await using var command = Command(sql, values);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<T>(); while (await reader.ReadAsync(token)) rows.Add(map(reader)); return rows;
    }
    private DbCommand Command(string sql, object?[] values)
    {
        var command = Connection.CreateCommand(); command.Transaction = Transaction; command.CommandText = sql;
        for (var i = 0; i < values.Length; i++)
        {
            var p = command.CreateParameter(); p.ParameterName = "p" + i;
            p.Value = values[i] ?? DBNull.Value; command.Parameters.Add(p);
        }
        return command;
    }
    internal async Task<long> Balance(Guid account, CancellationToken token)
        => await Scalar<long?>("SELECT balance FROM andril_economy.coin_wallets WHERE account_id=@p0 FOR UPDATE", token, account)
            ?? throw new FinancialContractException("wallet_contract");
    internal async Task WriteBalance(Guid account, long balance, DateTimeOffset now, CancellationToken token)
    {
        if (await Execute("UPDATE andril_economy.coin_wallets SET balance=@p0,concurrency_version=concurrency_version+1,updated_at_utc=@p1 WHERE account_id=@p2", token, balance, now, account) != 1)
            throw new FinancialContractException("wallet_contract");
    }
    internal async Task LockAccounts(IEnumerable<Guid> accounts, CancellationToken token)
    {
        var ids = accounts.Distinct().Order().ToArray();
        if (ids.Length == 0 || ids.Contains(Guid.Empty)) throw new FinancialContractException("identity");
        foreach (var id in ids)
            await Execute("SELECT pg_advisory_xact_lock(hashtextextended(@p0,0))", token, "andril:economy:wallet:" + id.ToString("D"));
        await Execute("SELECT set_config('andril.finance_accounts',@p0,true)", token, "{" + string.Join(",", ids) + "}");
    }
}
