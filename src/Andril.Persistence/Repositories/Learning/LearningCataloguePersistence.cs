using System.Data;
using Andril.Common.Accounts.Profiles;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Learning.Services;
using Andril.Persistence.DbContexts;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Andril.Persistence.Repositories.Learning;

public static class LearningCataloguePersistence
{
    public static ILearningCataloguePublicationReader CreateReader(AccountsDbContext accounts, ICurrentUser user,
        IPrivateProfileService profiles, string runtimeRole) =>
        new Reader(new LearningOwnerDocumentTransaction(accounts,user,profiles,runtimeRole,LearningPrivateDocument.Catalogue));

    public static ILearningCataloguePublisher CreatePublisher(DbContextOptions<LearningCatalogueDbContext> options,
        ILearningCatalogueCurationAuthority authority) => new Publisher(options,authority);

    public static ILearningHomeReader CreateHomeReader(AccountsDbContext accounts,ICurrentUser user,
        IPrivateProfileService profiles,string runtimeRole)=>new HomeReader(
            new LearningOwnerDocumentTransaction(accounts,user,profiles,runtimeRole,LearningPrivateDocument.Home));

    private sealed class HomeReader(ILearningDocumentBoundary boundary):ILearningHomeReader
    {
        public Task<LearningHomeResult> ReadAsync(CancellationToken cancellationToken=default)=>boundary.Run(async(db,owner,ct)=> {
            var account=await db.Database.SqlQueryRaw<string>("SELECT current_setting('andril.account',true) AS \"Value\"").SingleAsync(ct);
            if(!Guid.TryParse(account,out var accountId)||accountId==Guid.Empty)return new LearningHomeResult(LearningSetupReadState.Denied);
            var read=await new IsolatedLearningPreferencesStore(db).ReadUnderTransactionAsync(new(accountId,owner.Profile),ct);
            if(read.State!=LearningSetupReadState.Available||read.Snapshot is null)return new LearningHomeResult(read.State);
            await using var catalogue=new LearningCatalogueDbContext(new DbContextOptionsBuilder<LearningCatalogueDbContext>().UseNpgsql(db.Database.GetDbConnection()).Options);
            await catalogue.Database.UseTransactionAsync(db.Database.CurrentTransaction!.GetDbTransaction(),ct);
            var current=await Read(catalogue,ct);
            if(current.Publication is null)return new LearningHomeResult(LearningSetupReadState.Unavailable);
            var snapshot=read.Snapshot;var eligible=false;var facts=current.Publication.Eligibility();
            // Existing LRN-PD completion rule: one eligible Learning selection and one valid goal.
            // The existing snapshot constructor validates ALL row scopes, identities and goal text.
            // Historical retired selections remain stored and do not count.
            if(snapshot.Scope.AccountId!=accountId||snapshot.Scope.LearningProfileId!=owner.Profile)
                return new LearningHomeResult(LearningSetupReadState.Unavailable);
            foreach(var s in snapshot.Selections.Where(x=>x.Kind==LearningSkillSelectionKind.Learning))
            {
                try{facts.ValidateNewSelections([],[s.SkillId]);eligible=true;break;}
                catch(ArgumentException){ /* Historical identities are preserved without granting admission. */ }
            }
            if(!eligible||snapshot.Goals.Count==0)return new LearningHomeResult(LearningSetupReadState.Denied);
            return new LearningHomeResult(LearningSetupReadState.Available,new LearningHomeView(read.StorageRevision!,
                Array.AsReadOnly(snapshot.Selections.Select(x=>new LearningHomeSkill(x.Id,x.SkillId,x.Kind)).ToArray()),
                Array.AsReadOnly(snapshot.Goals.Select(x=>new LearningHomeGoal(x.Id,x.Text)).ToArray())));
        },failure=>new LearningHomeResult(failure==LearningDocumentFailure.Denied?LearningSetupReadState.Denied:LearningSetupReadState.Unavailable),cancellationToken);
    }

    private sealed class Reader(ILearningDocumentBoundary boundary) : ILearningCataloguePublicationReader
    {
        public Task<LearningCatalogueRead> ReadPublicationAsync(CancellationToken cancellationToken=default) => boundary.Run(
            async (db,_,ct) => {
                await using var catalogue = new LearningCatalogueDbContext(new DbContextOptionsBuilder<LearningCatalogueDbContext>()
                    .UseNpgsql(db.Database.GetDbConnection()).Options);
                await catalogue.Database.UseTransactionAsync(db.Database.CurrentTransaction!.GetDbTransaction(),ct);
                return await Read(catalogue,ct);
            },failure=>new LearningCatalogueRead(failure==LearningDocumentFailure.Denied ? LearningCatalogueOutcome.Denied : LearningCatalogueOutcome.Unavailable),cancellationToken);
        public async Task<LearningSkillCatalogueReadResult> ReadCurrentAsync(CancellationToken cancellationToken=default)
        {
            var r=await ReadPublicationAsync(cancellationToken);
            return r.Outcome==LearningCatalogueOutcome.Available && r.Publication is not null
                ? LearningSkillCatalogueReadResult.Available(r.Publication.Eligibility(),r.Publication.Revision.ToString("D"))
                : LearningSkillCatalogueReadResult.Unavailable();
        }
    }

    private static async Task<LearningCatalogueRead> Read(LearningCatalogueDbContext db,CancellationToken ct)
    {
        var head=await db.Database.SqlQueryRaw<Guid?>("SELECT andril_learning.lock_current_catalogue() AS \"Value\"").SingleAsync(ct);
        if(head is not Guid revision)return new(LearningCatalogueOutcome.Unavailable);
        var p=await db.Set<CataloguePublicationRow>().AsNoTracking().SingleAsync(x=>x.Revision==revision,ct);
        var categories=await db.Set<CatalogueCategoryRow>().AsNoTracking().Where(x=>x.Revision==revision).OrderBy(x=>x.Id)
            .Select(x=>new LearningCatalogueCategory(x.Id,x.Name)).ToArrayAsync(ct);
        var skills=await db.Set<CatalogueSkillRow>().AsNoTracking().Where(x=>x.Revision==revision).OrderBy(x=>x.Id)
            .Select(x=>new LearningCatalogueSkill(x.Id,x.CategoryId,x.Name,x.Approved,(LearningSkillCatalogueStatus)x.Status)).ToArrayAsync(ct);
        return new(LearningCatalogueOutcome.Available,new(revision,p.ApprovalReference,categories,skills));
    }
    internal static async Task<LearningCatalogueRead> ReadForTransaction(LearningDbContext db,CancellationToken ct)
    {
        await using var catalogue=new LearningCatalogueDbContext(new DbContextOptionsBuilder<LearningCatalogueDbContext>().UseNpgsql(db.Database.GetDbConnection()).Options);
        await catalogue.Database.UseTransactionAsync(db.Database.CurrentTransaction!.GetDbTransaction(),ct);
        return await Read(catalogue,ct);
    }

    private sealed class Publisher(DbContextOptions<LearningCatalogueDbContext> options, ILearningCatalogueCurationAuthority authority) : ILearningCataloguePublisher
    {
        public Task<LearningCatalogueOutcome> PublishAsync(Guid operationId,Guid? expectedRevision,
            LearningCataloguePublication publication,CancellationToken cancellationToken=default)
        {
            ArgumentNullException.ThrowIfNull(publication);
            if(operationId==Guid.Empty || expectedRevision==Guid.Empty)throw new ArgumentException("Invalid publication precondition.");
            cancellationToken.ThrowIfCancellationRequested();
            // No administrator identity, approval or capability is accepted from an HTTP request.
            // M6 supplies a coordinated current authority; there is deliberately no default implementation.
            return authority.WithAuthorizedPublicationAsync(operationId,publication,async ct=> {
                bool committing=false;
                try
                {
                    await using var db=new LearningCatalogueDbContext(options);
                    await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
                    // Single fixed resource lock; database unique operation/revision constraints also reject duplicates.
                    await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(143218,1)",ct);
                    var head=await db.Set<CatalogueHeadRow>().SingleAsync(x=>x.Id==1,ct);
                    if(head.Revision!=expectedRevision || await db.Set<CataloguePublicationRow>().AnyAsync(x=>x.OperationId==operationId || x.Revision==publication.Revision,ct))
                        return LearningCatalogueOutcome.Conflict;
                    db.Add(new CataloguePublicationRow { Revision=publication.Revision,OperationId=operationId,ApprovalReference=publication.ApprovalReference });
                    db.AddRange(publication.Categories.Select(x=>new CatalogueCategoryRow { Revision=publication.Revision,Id=x.Id,Name=x.Name }));
                    db.AddRange(publication.Skills.Select(x=>new CatalogueSkillRow { Revision=publication.Revision,Id=x.Id,CategoryId=x.CategoryId,Name=x.Name,Approved=x.Approved,Status=(int)x.Status }));
                    head.Revision=publication.Revision;
                    await db.SaveChangesAsync(ct); ct.ThrowIfCancellationRequested();
                    committing=true; await tx.CommitAsync(ct);
                    return LearningCatalogueOutcome.Available;
                }
                catch(OperationCanceledException) when(!committing && ct.IsCancellationRequested){throw;}
                catch(Exception ex) when(IsolatedLearningPreferencesStore.IsConflict(ex)) {return LearningCatalogueOutcome.Conflict;}
                catch(Exception ex) when(ex is NpgsqlException or DbUpdateException or OperationCanceledException)
                {return committing ? LearningCatalogueOutcome.CommitUnknown : LearningCatalogueOutcome.Unavailable;}
            },cancellationToken);
        }
    }
}
