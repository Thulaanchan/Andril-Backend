using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Andril.Common.Accounts.Profiles;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Andril.Persistence.Repositories.Learning;

/// <summary>Production M2 transaction composition. Does not reuse the isolated connection guard,
/// initialize revisions, fabricate catalogue authority, commit outside M2 or replay unknown operations.</summary>
public static class LearningSetupPersistence
{
    public static ILearningSetupMutationRepository Create(AccountsDbContext accounts,ICurrentUser user,IPrivateProfileService profiles,string role)=>
        new Repository(new LearningOwnerDocumentTransaction(accounts,user,profiles,role,LearningPrivateDocument.SetupWrite));
    public static ILearningSetupAccessBoundary CreateAccess(AccountsDbContext accounts,ICurrentUser user,IPrivateProfileService profiles,string role)=>
        new Access(new LearningOwnerDocumentTransaction(accounts,user,profiles,role,LearningPrivateDocument.SetupWrite));
    private sealed class ConflictException:Exception { }
    private static bool Conflict(Exception ex)=>ex is ConflictException || ex is PostgresException {SqlState:"23505",ConstraintName:"pk_learning_mutation_receipts"};
    private static Task<Guid> Account(LearningDbContext db,CancellationToken ct)=>db.Database.SqlQueryRaw<Guid>("SELECT nullif(current_setting('andril.account',true),'')::uuid AS \"Value\"").SingleAsync(ct);
    private sealed class Access(ILearningDocumentBoundary boundary):ILearningSetupAccessBoundary
    {
        public Task<LearningSetupAccessResult> CheckAsync(LearningSetupOperation operation,CancellationToken cancellationToken=default)
        {
            if(operation is not (LearningSetupOperation.ReadSetup or LearningSetupOperation.UpdateSetup))return Task.FromResult(LearningSetupAccessResult.Unavailable());
            return boundary.Run(async(db,owner,ct)=>LearningSetupAccessResult.Allowed(new(await Account(db,ct),owner.Profile)),
                f=>f==LearningDocumentFailure.Denied?LearningSetupAccessResult.Denied():LearningSetupAccessResult.Unavailable(),cancellationToken);
        }
    }
    private sealed class Repository(ILearningDocumentBoundary boundary):ILearningSetupMutationRepository
    {
        public Task<LearningSetupReadResult> ReadAsync(LearningSetupScope scope,CancellationToken cancellationToken=default)=>boundary.Run(async(db,owner,ct)=>{
            if(scope.AccountId!=await Account(db,ct)||scope.LearningProfileId!=owner.Profile)return LearningSetupReadResult.Denied();
            return await new IsolatedLearningPreferencesStore(db).ReadUnderTransactionAsync(scope,ct);
        },f=>f==LearningDocumentFailure.Denied?LearningSetupReadResult.Denied():LearningSetupReadResult.Unavailable(),cancellationToken);

        public Task<LearningSetupWriteOutcome> ReplaceAsync(LearningSetupSnapshot replacement,string expectedStorageRevision,string catalogueRevision,CancellationToken cancellationToken=default)=>
            ReplaceWithOperationAsync(Guid.NewGuid(),replacement,expectedStorageRevision,catalogueRevision,cancellationToken);
        public Task<LearningSetupWriteOutcome> ReplaceWithOperationAsync(Guid operationId,LearningSetupSnapshot replacement,string expectedStorageRevision,string catalogueRevision,CancellationToken cancellationToken=default)=>
            Write(operationId,replacement.Scope,replacement,null,expectedStorageRevision,catalogueRevision,cancellationToken);
        public Task<LearningSetupWriteOutcome> ChangeGoalAsync(Guid operationId,LearningSetupScope scope,LearningGoalChange change,string expectedRevision,CancellationToken cancellationToken=default)=>
            Write(operationId,scope,null,change,expectedRevision,null,cancellationToken);

        private Task<LearningSetupWriteOutcome> Write(Guid operation,LearningSetupScope scope,LearningSetupSnapshot? replacement,LearningGoalChange? goal,string expected,string? catalogueRevision,CancellationToken token)
        {
            if(operation==Guid.Empty)throw new ArgumentException("An operation identity is required.");
            if(!LearningSetupRevision.TryParse(expected,out var prior))return Task.FromResult(LearningSetupWriteOutcome.Conflict);
            return boundary.Run(async(db,owner,ct)=>{
                if(scope.AccountId!=await Account(db,ct)||scope.LearningProfileId!=owner.Profile)throw new ProfileAccessDeniedException();
                // Profile resource first, then catalogue head. Both fences survive through M2 commit.
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT andril_learning.lock_profile_revision({scope.LearningProfileId},{scope.AccountId})",ct);
                if(await db.Database.SqlQuery<int>($"SELECT count(*)::integer AS \"Value\" FROM andril_learning.learning_mutation_receipts WHERE operation_id={operation} AND learning_profile_id={scope.LearningProfileId} AND module='learning'").SingleAsync(ct)!=0)
                    throw new ConflictException();
                var store=new IsolatedLearningPreferencesStore(db);
                IsolatedLearningPreferencesStore.ReplacementState prepared;
                if(replacement is not null)
                {
                    var current=await LearningCataloguePersistence.ReadForTransaction(db,ct);
                    if(current.Publication is null)throw new ProfileContractPendingException();
                    if(current.Publication.Revision.ToString("D")!=catalogueRevision)throw new ConflictException();
                    prepared=await store.PrepareReplacementAsync(replacement,expected,current.Publication.Eligibility(),ct);
                }
                else prepared=await store.PrepareGoalAsync(scope,goal!,expected,ct);
                if(prepared==IsolatedLearningPreferencesStore.ReplacementState.Conflict)throw new ConflictException();
                if(prepared!=IsolatedLearningPreferencesStore.ReplacementState.Prepared)throw new ProfileContractPendingException();
                var result=await store.ReadUnderTransactionAsync(scope,ct);
                if(!LearningSetupRevision.TryParse(result.StorageRevision,out var revision))throw new ProfileContractPendingException();
                var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{
                    Kind=goal?.Kind.ToString()??"selections",GoalId=goal?.GoalId,Text=goal?.Text,
                    Selections=replacement?.Selections.OrderBy(x=>x.Id).Select(x=>new{x.Id,x.SkillId,x.Kind}) }))));
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_learning.learning_mutation_receipts(operation_id,learning_profile_id,module,generation_id,expected_version,result_version,intent_hash) VALUES({operation},{scope.LearningProfileId},'learning',{revision!.GenerationId},{prior!.Version},{revision.Version},{hash})",ct);
                return LearningSetupWriteOutcome.Committed;
            },f=>f switch{LearningDocumentFailure.Denied=>LearningSetupWriteOutcome.Denied,LearningDocumentFailure.Conflict=>LearningSetupWriteOutcome.Conflict,
                LearningDocumentFailure.CommitUnknown=>LearningSetupWriteOutcome.CommitUnknown,_=>LearningSetupWriteOutcome.Unavailable},token,write:true,additionalConflict:Conflict);
        }
    }
}
