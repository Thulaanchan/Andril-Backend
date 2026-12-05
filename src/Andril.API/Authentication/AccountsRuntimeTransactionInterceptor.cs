using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Andril.API.Authentication;

internal sealed class AccountsRuntimeTransactionInterceptor(AccountsRuntimeGrantInterceptor grant)
    : DbTransactionInterceptor
{
    public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
    {
        await grant.PreissueTransactionAsync(connection, cancellationToken);
        return result;
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction,
        TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        grant.EndTransaction(transaction.Connection!);
        return Task.CompletedTask;
    }

    public override Task TransactionRolledBackAsync(DbTransaction transaction,
        TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        grant.EndTransaction(transaction.Connection!);
        return Task.CompletedTask;
    }
}
