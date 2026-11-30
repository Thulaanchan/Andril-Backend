using System.Data;
using System.Data.Common;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Economy.Wallet;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Andril.API.Authorization.Economy;

// Canonical account lookup under the narrowly scoped read policy. Resolving an
// account is not a financial permission; the live authority runs afterward.
internal sealed class ReadonlyFinancialAccountResolver(EconomyDbContext db,ICurrentUser caller,
    IOnboardingIdentity confirmed) : IWalletAccountResolver
{
    public async Task<Guid> ResolveAccountIdAsync(CancellationToken token=default)
    {
        try { return await ResolveAsync(token); }
        catch(Exception error) when(error is DbException or TimeoutException
            || error is InvalidOperationException {InnerException:DbException or TimeoutException})
        { throw new AccountStoreUnavailableException(); }
    }

    private async Task<Guid> ResolveAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!caller.IsAuthenticated || caller.UserId is not Guid subject || subject==Guid.Empty || !confirmed.IsConfirmedFor(subject))
            throw new AccountAuthenticationRequiredException();
        if (db.Database.CurrentTransaction is not null) throw new FinancialContractException("authority_transaction_contract");
        await using var transaction=await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted,token);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('andril.subject',{subject.ToString()},true),set_config('andril.authority_read','wallet',true)",token);
        var account=await db.Set<Account>().AsNoTracking().SingleOrDefaultAsync(a=>a.SupabaseUserId==subject,token);
        token.ThrowIfCancellationRequested();
        if (!caller.IsAuthenticated || caller.UserId!=subject || !confirmed.IsConfirmedFor(subject))
            throw new AccountAuthenticationRequiredException();
        if(account is null || account.Id==Guid.Empty || account.SupabaseUserId!=subject)
            throw new FinancialContractException("permission");
        await transaction.CommitAsync(token);
        return account.Id;
    }
}
