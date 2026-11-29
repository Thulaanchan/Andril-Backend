using Andril.Common.Accounts.Profiles;
using Andril.Learning.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Learning;

public static class LearningSetupReadPersistence
{
    public static ILearningSetupSnapshotReader Create(AccountsDbContext accounts,ICurrentUser user,IPrivateProfileService profiles,string role)
        =>new Reader(new LearningOwnerDocumentTransaction(accounts,user,profiles,role,LearningPrivateDocument.SetupRead));
    private sealed class Reader(ILearningDocumentBoundary boundary):ILearningSetupSnapshotReader
    {
        public Task<LearningSetupReadResult> ReadAsync(CancellationToken cancellationToken=default)=>boundary.Run(async(db,owner,ct)=>
        {
            var account=await db.Database.SqlQueryRaw<string>("SELECT current_setting('andril.account',true) AS \"Value\"").SingleAsync(ct);
            if(!Guid.TryParse(account,out var accountId)||accountId==Guid.Empty)return LearningSetupReadResult.Denied();
            // No initialization or synthetic empty revision. Historical identities remain unchanged.
            return await new IsolatedLearningPreferencesStore(db).ReadUnderTransactionAsync(new(accountId,owner.Profile),ct);
        },failure=>failure==LearningDocumentFailure.Denied?LearningSetupReadResult.Denied():LearningSetupReadResult.Unavailable(),cancellationToken);
    }
}
