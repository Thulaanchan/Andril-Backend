using System.Data;
using System.Net;
using System.Net.Http.Json;
using Andril.API.Extensions;
using Andril.Common.Accounts.Profiles;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Common;
using Andril.Persistence.Repositories.Learning;
using Andril.Learning.Services;
using Andril.API.Controllers.Learning;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Xunit;
using Basis=Andril.IntegrationTests.Database.LearningPrivateCvRuntimePostgresTests.Fixture;
using SocialHttpFixture=Andril.IntegrationTests.Database.SocialQuestionnaireHttpPostgresTests;
using Andril.API.Authorization.Admin;
using Andril.Common.Accounts.Onboarding;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Andril.IntegrationTests.Database;

public sealed class LearningCataloguePostgresTests
{
    private sealed class SyntheticAdminGrant:IAdminPermissionReader
    {
        public Task<bool> HasPermissionAsync(string verifiedSubject,string permission,string? moduleScope,CancellationToken cancellationToken=default)=>
            Task.FromResult(permission=="synthetic.catalogue.publish"&&moduleScope=="learning");
    }
    private static async Task<WebApplication> AdminHost(Fixture f,SharedGroupsDatabase.Actor actor,bool publicationAllowed)
    {
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Testing"});builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{{"Learning:CatalogueAdministration:Enabled","true"},{"Learning:CatalogueAdministration:Permission","synthetic.catalogue.publish"}});
        builder.Services.AddSingleton<ICurrentUser>(actor);builder.Services.AddSingleton<IOnboardingIdentity>(actor);builder.Services.AddSingleton<IAdminPermissionReader,SyntheticAdminGrant>();
        builder.Services.AddSingleton<ILearningCatalogueCurationAuthority>(new SyntheticAuthority(publicationAllowed));builder.Services.AddSingleton(f.Publisher(publicationAllowed));
        builder.Services.AddAuthentication("synthetic-admin").AddScheme<AuthenticationSchemeOptions,SocialHttpFixture.FixtureAuthentication>("synthetic-admin",_=>{});
        builder.Services.AddVerifiedLearningCatalogueAdministration(builder.Configuration);var app=builder.Build();app.UseAuthentication();app.UseAuthorization();app.MapVerifiedLearningCatalogueAdministration();await app.StartAsync();return app;
    }
    private sealed class SyntheticAuthority(bool permitted=true):ILearningCatalogueCurationAuthority
    {
        public Task<LearningCatalogueOutcome> WithAuthorizedPublicationAsync(Guid operationId,LearningCataloguePublication publication,
            Func<CancellationToken,Task<LearningCatalogueOutcome>> action,CancellationToken cancellationToken=default) =>
            permitted ? action(cancellationToken) : Task.FromResult(LearningCatalogueOutcome.Denied);
    }
    private sealed class Fixture(Basis basis):IAsyncDisposable
    {
        internal SharedGroupsDatabase Groups=>basis.Groups;
        internal string Role{get;}="learning_catalogue_"+Guid.NewGuid().ToString("N"); private bool created;
        internal string WriterRole{get;}="learning_setup_write_"+Guid.NewGuid().ToString("N");private bool writerCreated;
        internal DbContextOptions<LearningCatalogueDbContext> Options=>new DbContextOptionsBuilder<LearningCatalogueDbContext>().UseNpgsql(Groups.Database.ConnectionString).Options;
        internal static async Task<Fixture> Create()
        {
            var f=new Fixture(await Basis.Create());
            try
            {
                await using var catalogue=new LearningCatalogueDbContext(f.Options); await catalogue.Database.MigrateAsync();
                Assert.False(catalogue.Database.HasPendingModelChanges());
                await using var db=f.Groups.Database.OpenAccounts(); using var q=new NpgsqlCommandBuilder(); var role=q.QuoteIdentifier(f.Role);
                var sql=$"CREATE ROLE {role} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE; GRANT {role} TO CURRENT_USER";
                await db.Database.ExecuteSqlRawAsync(sql); f.created=true;
                await db.Database.ExecuteSqlRawAsync(LearningCatalogueRuntimePermissions.ReadSql(f.Role));
                await db.Database.ExecuteSqlRawAsync(LearningSetupReadRuntimePermissions.GrantSql(f.Role));
                var writer=q.QuoteIdentifier(f.WriterRole);var writerSql=$"CREATE ROLE {writer} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE; GRANT {writer} TO CURRENT_USER";
                await db.Database.ExecuteSqlRawAsync(writerSql);f.writerCreated=true;
                await db.Database.ExecuteSqlRawAsync(LearningCatalogueRuntimePermissions.SetupMutationSql(f.WriterRole));return f;
            }
            catch {await f.DisposeAsync();throw;}
        }
        internal ILearningCataloguePublisher Publisher(bool permitted=true)=>LearningCataloguePersistence.CreatePublisher(Options,new SyntheticAuthority(permitted));
        internal ILearningCataloguePublicationReader Reader(AccountsDbContext db,SharedGroupsDatabase.Actor actor)=>LearningCataloguePersistence.CreateReader(db,actor,
            new PrivateProfileService(actor,actor,new AccountRepository(db),new PrivateProfileRepository(db),new LearningPrivateCvRuntimePostgresTests.Policies(),TimeProvider.System),Role);
        internal ILearningHomeReader Home(AccountsDbContext db,SharedGroupsDatabase.Actor actor)=>LearningCataloguePersistence.CreateHomeReader(db,actor,
            new PrivateProfileService(actor,actor,new AccountRepository(db),new PrivateProfileRepository(db),new LearningPrivateCvRuntimePostgresTests.Policies(),TimeProvider.System),Role);
        internal ILearningSetupMutationRepository Writer(AccountsDbContext db,SharedGroupsDatabase.Actor actor)=>LearningSetupPersistence.Create(db,actor,
            new PrivateProfileService(actor,actor,new AccountRepository(db),new PrivateProfileRepository(db),new LearningPrivateCvRuntimePostgresTests.Policies(),TimeProvider.System),WriterRole);
        internal LearningPreferencesApplicationService Service(AccountsDbContext db,SharedGroupsDatabase.Actor actor)=>new(LearningSetupPersistence.CreateAccess(db,actor,
            new PrivateProfileService(actor,actor,new AccountRepository(db),new PrivateProfileRepository(db),new LearningPrivateCvRuntimePostgresTests.Policies(),TimeProvider.System),WriterRole),Writer(db,actor),Reader(db,actor));
        public async ValueTask DisposeAsync(){try{if(writerCreated)await Groups.Database.DropRuntimeRoleAsync(WriterRole);}finally{try{if(created)await Groups.Database.DropRuntimeRoleAsync(Role);}finally{await basis.DisposeAsync();}}}
    }
    private static LearningCataloguePublication Publication(Guid? skill=null,string name="Synthetic skill",LearningSkillCatalogueStatus status=LearningSkillCatalogueStatus.Active)
    {
        var category=Guid.NewGuid();return new(Guid.NewGuid(),"SYNTHETIC-PRODUCT-APPROVAL-NOT-FOR-PRODUCTION",[new(category,"Synthetic category")],
            [new(skill??Guid.NewGuid(),category,name,true,status),new(Guid.NewGuid(),category,"Unapproved private draft",false,LearningSkillCatalogueStatus.Active)]);
    }
    [LocalPostgresFact]
    public async Task UnconfiguredCatalogueIsUnavailableAndDeniedCurationWritesNothing()
    {
        await using var f=await Fixture.Create();var a=await f.Groups.SeedAsync("learning");await using var db=f.Groups.Database.OpenAccounts();
        Assert.Equal(LearningCatalogueOutcome.Unavailable,(await f.Reader(db,a).ReadPublicationAsync()).Outcome);
        Assert.Equal(LearningCatalogueOutcome.Denied,await f.Publisher(false).PublishAsync(Guid.NewGuid(),null,Publication()));
        Assert.Equal(LearningSkillCatalogueReadState.Unavailable,(await f.Reader(db,a).ReadCurrentAsync()).State);
    }
    [LocalPostgresFact]
    public async Task PublicationsRoundTripStableSkillsCategoriesRevisionsAndPreserveHistory()
    {
        await using var f=await Fixture.Create();var a=await f.Groups.SeedAsync("learning");var p=Publication();
        Assert.Equal(LearningCatalogueOutcome.Available,await f.Publisher().PublishAsync(Guid.NewGuid(),null,p));
        await using var db=f.Groups.Database.OpenAccounts();var reader=f.Reader(db,a);var first=await reader.ReadPublicationAsync();
        Assert.Equal(p.Revision,first.Publication!.Revision);Assert.Equal(p.Skills.OrderBy(x=>x.Id),first.Publication.Skills);
        var next=Publication(p.Skills[0].Id,"Renamed",LearningSkillCatalogueStatus.Retired);
        Assert.Equal(LearningCatalogueOutcome.Available,await f.Publisher().PublishAsync(Guid.NewGuid(),p.Revision,next));
        Assert.Equal(next.Revision,(await reader.ReadPublicationAsync()).Publication!.Revision);
        var current=await reader.ReadCurrentAsync();Assert.Throws<ArgumentException>(()=>current.Catalogue!.ValidateNewSelections([p.Skills[0].Id],[]));
        await using var owner=new LearningCatalogueDbContext(f.Options);
        Assert.Equal(2,await owner.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM andril_learning.skill_catalogue_publications").SingleAsync());
        Assert.Equal("Synthetic skill",await owner.Database.SqlQuery<string>($"SELECT name AS \"Value\" FROM andril_learning.skill_catalogue_skills WHERE revision={p.Revision} AND id={p.Skills[0].Id}").SingleAsync());
    }
    [LocalPostgresFact]
    public async Task DuplicateOperationsAndStaleRevisionsCannotPartiallyPublish()
    {
        await using var f=await Fixture.Create();var p=Publication();var operation=Guid.NewGuid();
        Assert.Equal(LearningCatalogueOutcome.Available,await f.Publisher().PublishAsync(operation,null,p));
        Assert.Equal(LearningCatalogueOutcome.Conflict,await f.Publisher().PublishAsync(operation,p.Revision,Publication()));
        Assert.Equal(LearningCatalogueOutcome.Conflict,await f.Publisher().PublishAsync(Guid.NewGuid(),null,Publication()));
        await using var db=f.Groups.Database.OpenAccounts();var actor=await f.Groups.SeedAsync("learning");
        Assert.Equal(p.Revision,(await f.Reader(db,actor).ReadPublicationAsync()).Publication!.Revision);
    }
    [LocalPostgresFact]
    public async Task IndependentConcurrentPublicationsHaveOneWinnerAndNoMergedPartialSnapshot()
    {
        await using var f=await Fixture.Create();var initial=Publication();Assert.Equal(LearningCatalogueOutcome.Available,await f.Publisher().PublishAsync(Guid.NewGuid(),null,initial));
        var first=Publication();var second=Publication();var results=await Task.WhenAll(f.Publisher().PublishAsync(Guid.NewGuid(),initial.Revision,first),f.Publisher().PublishAsync(Guid.NewGuid(),initial.Revision,second));
        Assert.Single(results,x=>x==LearningCatalogueOutcome.Available);Assert.Single(results,x=>x==LearningCatalogueOutcome.Conflict);
        var a=await f.Groups.SeedAsync("learning");await using var db=f.Groups.Database.OpenAccounts();var p=(await f.Reader(db,a).ReadPublicationAsync()).Publication!;
        Assert.Contains(p.Revision,new[]{first.Revision,second.Revision});Assert.Equal(2,p.Skills.Count);
        await using var owner=new LearningCatalogueDbContext(f.Options);
        Assert.Equal(2,await owner.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM andril_learning.skill_catalogue_publications").SingleAsync());
    }
    [LocalPostgresFact]
    public async Task CurrentLifecycleModuleAndPolicyAreRequiredAndRevocationPreservesCatalogue()
    {
        await using var f=await Fixture.Create();var p=Publication();await f.Publisher().PublishAsync(Guid.NewGuid(),null,p);
        await using var db=f.Groups.Database.OpenAccounts();
        foreach(var actor in new[]{await f.Groups.SeedAsync("hobbies"),await f.Groups.SeedAsync("learning",active:false),await f.Groups.SeedAsync("learning",minor:true)})
            Assert.Equal(LearningCatalogueOutcome.Denied,(await f.Reader(db,actor).ReadPublicationAsync()).Outcome);
        var a=await f.Groups.SeedAsync("learning");Assert.Equal(LearningCatalogueOutcome.Available,(await f.Reader(db,a).ReadPublicationAsync()).Outcome);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM andril_identity.account_policy_records WHERE account_id={a.Account} AND action='privacy_acknowledged'");
        Assert.Equal(LearningCatalogueOutcome.Denied,(await f.Reader(db,a).ReadPublicationAsync()).Outcome);
        await using var owner=new LearningCatalogueDbContext(f.Options);Assert.Equal(1,await owner.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM andril_learning.skill_catalogue_publications").SingleAsync());
    }
    [LocalPostgresFact]
    public async Task ActualHttpReturnsOnlyApprovedActivePublicFieldsAndRequiresConfirmedOwner()
    {
        await using var f=await Fixture.Create();var a=await f.Groups.SeedAsync("learning");var p=Publication();await f.Publisher().PublishAsync(Guid.NewGuid(),null,p);
        using var host=new SharedGroupsHttpHost(f.Groups,learningCatalogueRole:f.Role);using var http=host.CreateClient(new(){BaseAddress=new Uri("https://localhost")});const string route="/api/v1/learning/catalogue/skills";
        Assert.Equal(HttpStatusCode.Unauthorized,(await http.GetAsync(route)).StatusCode);http.DefaultRequestHeaders.Authorization=new("Bearer","unconfirmed-"+a.Subject);
        Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync(route)).StatusCode);http.DefaultRequestHeaders.Authorization=new("Bearer","confirmed-"+a.Subject);
        using var result=await http.GetAsync(route);Assert.Equal(HttpStatusCode.OK,result.StatusCode);Assert.True(result.Headers.CacheControl!.NoStore);
        var json=await result.Content.ReadAsStringAsync();Assert.DoesNotContain("approvalReference",json);Assert.DoesNotContain("Unapproved private draft",json);Assert.DoesNotContain(a.Profile.ToString(),json);
        var body=await result.Content.ReadFromJsonAsync<LearningCatalogueResponse>();Assert.Equal(p.Revision.ToString("D"),body!.Revision);Assert.Equal(p.Skills[0].Id,Assert.Single(body.Skills).SkillId);
        Assert.Equal(HttpStatusCode.MethodNotAllowed,(await http.PostAsJsonAsync(route,new {approved=true})).StatusCode);
    }
    [LocalPostgresFact]
    public async Task RestrictedReaderCannotWriteOrReadForeignIdentityAndCancellationReleasesTransaction()
    {
        await using var f=await Fixture.Create();var a=await f.Groups.SeedAsync("learning");await using var db=f.Groups.Database.OpenAccounts();
        using var cancel=new CancellationTokenSource();cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>f.Reader(db,a).ReadPublicationAsync(cancel.Token));Assert.Null(db.Database.CurrentTransaction);
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);await Basis.Bind(db,a);await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('role',{f.Role},true)");
        Assert.True(await db.Database.SqlQueryRaw<bool>("SELECT row_security_active('andril_learning.skill_catalogue_head') AND (SELECT relforcerowsecurity FROM pg_class WHERE oid='andril_learning.skill_catalogue_head'::regclass) AS \"Value\"").SingleAsync());
        Assert.False(await db.Database.SqlQueryRaw<bool>("SELECT has_table_privilege(current_user,'andril_learning.skill_catalogue_head','UPDATE') OR has_table_privilege(current_user,'andril_learning.skill_catalogue_skills','INSERT') AS \"Value\"").SingleAsync());
        await tx.CreateSavepointAsync("denied");var denied=await Assert.ThrowsAsync<PostgresException>(()=>db.Database.ExecuteSqlRawAsync("UPDATE andril_learning.skill_catalogue_head SET revision=NULL"));Assert.Equal("42501",denied.SqlState);await tx.RollbackToSavepointAsync("denied");
        denied=await Assert.ThrowsAsync<PostgresException>(()=>db.Database.ExecuteSqlRawAsync("SELECT * FROM andril_identity.accounts"));Assert.Equal("42501",denied.SqlState);
    }
    [LocalPostgresFact]
    public async Task MigrationRollbackAndReapplyLeaveExistingLearningSelectionsIntact()
    {
        await using var f=await Fixture.Create();var a=await f.Groups.SeedAsync("learning");await using var db=f.Groups.Database.OpenAccounts();
        var skill=Guid.NewGuid();await using(var tx=await db.Database.BeginTransactionAsync()){
            await Basis.Bind(db,a);await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_learning.learning_skill_selections(id,learning_profile_id,module,skill_id,kind) VALUES({Guid.NewGuid()},{a.Profile},'learning',{skill},2)");await tx.CommitAsync();}
        await using var catalogue=new LearningCatalogueDbContext(f.Options);var migrator=catalogue.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("0");await migrator.MigrateAsync();Assert.False(catalogue.Database.HasPendingModelChanges());
        Assert.Equal(1,await catalogue.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM andril_learning.learning_profile_revisions").SingleAsync());
        await using(var tx=await db.Database.BeginTransactionAsync()) {await Basis.Bind(db,a);Assert.Equal(skill,await db.Database.SqlQueryRaw<Guid>("SELECT skill_id AS \"Value\" FROM andril_learning.learning_skill_selections").SingleAsync());await tx.RollbackAsync();}
        Assert.Equal(0,await catalogue.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM andril_learning.skill_catalogue_publications").SingleAsync());
    }
    [LocalPostgresFact]
    public async Task HomeRequiresCurrentCatalogueLearningSelectionAndGoalWithoutChangingStoredPreferences()
    {
        await using var f=await Fixture.Create();var a=await f.Groups.SeedAsync("learning");await using var db=f.Groups.Database.OpenAccounts();
        Assert.Equal(LearningSetupReadState.Unavailable,(await f.Home(db,a).ReadAsync()).State);
        var p=Publication();await f.Publisher().PublishAsync(Guid.NewGuid(),null,p);
        Assert.Equal(LearningSetupReadState.Denied,(await f.Home(db,a).ReadAsync()).State);
        await using(var tx=await db.Database.BeginTransactionAsync()){
            await Basis.Bind(db,a);await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_learning.learning_personal_goals(id,learning_profile_id,module,text) VALUES({Guid.NewGuid()},{a.Profile},'learning','Private goal')");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_learning.learning_skill_selections(id,learning_profile_id,module,skill_id,kind) VALUES({Guid.NewGuid()},{a.Profile},'learning',{p.Skills[0].Id},1)");await tx.CommitAsync();}
        Assert.Equal(LearningSetupReadState.Denied,(await f.Home(db,a).ReadAsync()).State);
        await using(var tx=await db.Database.BeginTransactionAsync()){
            await Basis.Bind(db,a);await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_learning.learning_skill_selections(id,learning_profile_id,module,skill_id,kind) VALUES({Guid.NewGuid()},{a.Profile},'learning',{p.Skills[0].Id},2)");await tx.CommitAsync();}
        var admitted=await f.Home(db,a).ReadAsync();Assert.Equal(LearningSetupReadState.Available,admitted.State);Assert.Equal(2,admitted.Home!.Skills.Count);Assert.Equal("Private goal",Assert.Single(admitted.Home.Goals).Text);
        var retired=Publication(p.Skills[0].Id,"Renamed",LearningSkillCatalogueStatus.Retired);await f.Publisher().PublishAsync(Guid.NewGuid(),p.Revision,retired);
        Assert.Equal(LearningSetupReadState.Denied,(await f.Home(db,a).ReadAsync()).State);
        var saved=await LearningSetupReadPersistence.Create(db,a,new PrivateProfileService(a,a,new AccountRepository(db),new PrivateProfileRepository(db),new LearningPrivateCvRuntimePostgresTests.Policies(),TimeProvider.System),f.Role).ReadAsync();
        Assert.Equal(admitted.Home.Revision,saved.StorageRevision);Assert.Equal(2,saved.Snapshot!.Selections.Count);Assert.Single(saved.Snapshot.Goals);
    }
    [LocalPostgresFact]
    public async Task HomeHttpRemainsUnavailableWithoutPublicationAndDeniesInactiveAndForeignModule()
    {
        await using var f=await Fixture.Create();var a=await f.Groups.SeedAsync("learning");using var host=new SharedGroupsHttpHost(f.Groups,learningHomeRole:f.Role);
        using var http=host.CreateClient(new(){BaseAddress=new Uri("https://localhost")});const string route="/api/learning/home";
        Assert.Equal(HttpStatusCode.Unauthorized,(await http.GetAsync(route)).StatusCode);
        http.DefaultRequestHeaders.Authorization=new("Bearer","unconfirmed-"+a.Subject);Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync(route)).StatusCode);
        http.DefaultRequestHeaders.Authorization=new("Bearer","confirmed-"+a.Subject);using var unavailable=await http.GetAsync(route);Assert.Equal(HttpStatusCode.ServiceUnavailable,unavailable.StatusCode);Assert.True(unavailable.Headers.CacheControl!.NoStore);
        await using var db=f.Groups.Database.OpenAccounts();
        foreach(var actor in new[]{await f.Groups.SeedAsync("hobbies"),await f.Groups.SeedAsync("learning",active:false)}){
            Assert.Equal(LearningSetupReadState.Denied,(await f.Home(db,actor).ReadAsync()).State);
            http.DefaultRequestHeaders.Authorization=new("Bearer","confirmed-"+actor.Subject);Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync(route)).StatusCode);}
    }
    [LocalPostgresFact]
    public async Task ProductionSetupPersistsSelectionsAndGoalsWithNoOpRevisionAndDuplicateOperationProtection()
    {
        await using var f=await Fixture.Create();var actor=await f.Groups.SeedAsync("learning");var p=Publication();await f.Publisher().PublishAsync(Guid.NewGuid(),null,p);
        await using var db=f.Groups.Database.OpenAccounts();var service=f.Service(db,actor);var before=await service.ReadAsync();Assert.Equal(LearningSetupReadState.Available,before.State);
        var operation=Guid.NewGuid();Assert.Equal(LearningSetupWriteOutcome.Committed,await service.UpdateSelectionsWithOperationAsync(operation,[p.Skills[0].Id],[p.Skills[0].Id],before.StorageRevision!));
        var selections=await service.ReadAsync();Assert.NotEqual(before.StorageRevision,selections.StorageRevision);Assert.Equal(2,selections.Snapshot!.Selections.Count);
        Assert.Equal(LearningSetupWriteOutcome.Conflict,await service.UpdateSelectionsWithOperationAsync(operation,[],[],selections.StorageRevision!));
        var goal=LearningGoalChange.Create("Original approved goal");Assert.Equal(LearningSetupWriteOutcome.Committed,await service.ChangeGoalAsync(Guid.NewGuid(),goal,selections.StorageRevision!));
        var after=await service.ReadAsync();Assert.Equal(LearningSetupReadState.Available,(await f.Home(db,actor).ReadAsync()).State);
        Assert.Equal(LearningSetupWriteOutcome.Committed,await service.ChangeGoalAsync(Guid.NewGuid(),LearningGoalChange.Edit(goal.GoalId,goal.Text!),after.StorageRevision!));
        Assert.Equal(after.StorageRevision,(await service.ReadAsync()).StorageRevision);
        Assert.Equal(LearningSetupWriteOutcome.Committed,await service.ChangeGoalAsync(Guid.NewGuid(),LearningGoalChange.Remove(goal.GoalId),after.StorageRevision!));
        Assert.Empty((await service.ReadAsync()).Snapshot!.Goals);Assert.Equal(LearningSetupReadState.Denied,(await f.Home(db,actor).ReadAsync()).State);
    }
    [LocalPostgresFact]
    public async Task ProductionSetupRejectsStaleCatalogueInvalidSkillsForeignScopesAndCancelledWorkAtomically()
    {
        await using var f=await Fixture.Create();var actor=await f.Groups.SeedAsync("learning");var other=await f.Groups.SeedAsync("learning");var p=Publication();await f.Publisher().PublishAsync(Guid.NewGuid(),null,p);
        await using var db=f.Groups.Database.OpenAccounts();var service=f.Service(db,actor);var before=await service.ReadAsync();
        await Assert.ThrowsAsync<ArgumentException>(()=>service.UpdateSelectionsWithOperationAsync(Guid.NewGuid(),[],[Guid.NewGuid()],before.StorageRevision!));
        var preferences=new LearningPreferences(actor.Account,actor.Profile);preferences.UpdateSelections([],[],[p.Skills[0].Id],p.Eligibility());
        var replacement=new LearningSetupSnapshot(new(actor.Account,actor.Profile),[LearningSkillSelection.CreateFromPreferences(Guid.NewGuid(),preferences,p.Skills[0].Id,LearningSkillSelectionKind.Learning)],[]);
        var next=Publication(p.Skills[0].Id);await f.Publisher().PublishAsync(Guid.NewGuid(),p.Revision,next);
        Assert.Equal(LearningSetupWriteOutcome.Conflict,await f.Writer(db,actor).ReplaceWithOperationAsync(Guid.NewGuid(),replacement,before.StorageRevision!,p.Revision.ToString("D")));
        Assert.Equal(LearningSetupReadState.Denied,(await f.Writer(db,other).ReadAsync(replacement.Scope)).State);
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.ChangeGoalAsync(Guid.NewGuid(),LearningGoalChange.Create("not committed"),before.StorageRevision!,cancelled.Token));
        var after=await service.ReadAsync();Assert.Equal(before.StorageRevision,after.StorageRevision);Assert.Empty(after.Snapshot!.Selections);Assert.Empty(after.Snapshot.Goals);
    }
    [LocalPostgresFact]
    public async Task ProductionSetupHttpUsesExistingDtosHeadersAndOwnerAuthorizationWithoutCatalogueWriteGrants()
    {
        await using var f=await Fixture.Create();var actor=await f.Groups.SeedAsync("learning");var p=Publication();await f.Publisher().PublishAsync(Guid.NewGuid(),null,p);
        using var host=new SharedGroupsHttpHost(f.Groups,learningSetupReadRole:f.Role,learningCatalogueRole:f.Role,learningHomeRole:f.Role,learningSetupWriteRole:f.WriterRole);
        using var http=host.CreateClient(new(){BaseAddress=new Uri("https://localhost")});http.DefaultRequestHeaders.Authorization=new("Bearer","confirmed-"+actor.Subject);
        var before=await http.GetFromJsonAsync<LearningSetupResponse>(ControlledLearningSetupEndpoints.Root);Assert.NotNull(before);
        http.DefaultRequestHeaders.Add("Idempotency-Key",Guid.NewGuid().ToString());
        using var selection=await http.PutAsJsonAsync(ControlledLearningSetupEndpoints.Root+"/selections",new{expectedRevision=before.Revision,teachingSkills=Array.Empty<Guid>(),learningSkills=new[]{p.Skills[0].Id}});Assert.Equal(HttpStatusCode.NoContent,selection.StatusCode);
        var after=await http.GetFromJsonAsync<LearningSetupResponse>(ControlledLearningSetupEndpoints.Root);Assert.Equal(p.Skills[0].Id,Assert.Single(after!.LearningSkills));
        http.DefaultRequestHeaders.Remove("Idempotency-Key");http.DefaultRequestHeaders.Add("Idempotency-Key",Guid.NewGuid().ToString());
        using var goal=await http.PostAsJsonAsync(ControlledLearningSetupEndpoints.Root+"/goals",new{expectedRevision=after.Revision,text="Owner goal"});Assert.Equal(HttpStatusCode.NoContent,goal.StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await http.GetAsync("/api/learning/home")).StatusCode);
        using var stale=await http.PutAsJsonAsync(ControlledLearningSetupEndpoints.Root+"/selections",new{expectedRevision=before.Revision,teachingSkills=Array.Empty<Guid>(),learningSkills=Array.Empty<Guid>()});Assert.Equal(HttpStatusCode.Conflict,stale.StatusCode);
        await using var db=f.Groups.Database.OpenAccounts();await using var tx=await db.Database.BeginTransactionAsync();await Basis.Bind(db,actor);await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('role',{f.WriterRole},true)");
        Assert.False(await db.Database.SqlQueryRaw<bool>("SELECT has_table_privilege(current_user,'andril_learning.skill_catalogue_head','UPDATE') OR has_table_privilege(current_user,'andril_learning.learning_profile_revisions','UPDATE') OR has_table_privilege(current_user,'andril_learning.learning_mutation_receipts','DELETE') AS \"Value\"").SingleAsync());
    }
    [LocalPostgresFact]
    public async Task CataloguePublicationHttpCommitsExactReviewedSnapshotAndRejectsStaleAndDuplicateOperations()
    {
        await using var f=await Fixture.Create();var actor=await f.Groups.SeedAsync("learning");await using var app=await AdminHost(f,actor,true);using var http=app.GetTestClient();http.DefaultRequestHeaders.Authorization=new("Bearer","confirmed-"+actor.Subject);
        var p=Publication();var request=new LearningCataloguePublishRequest(p.Revision,null,p.ApprovalReference,p.Categories.Select(x=>new LearningCatalogueCategoryInput(x.Id,x.Name)).ToArray(),p.Skills.Select(x=>new LearningCatalogueSkillInput(x.Id,x.CategoryId,x.Name,x.Approved,x.Status)).ToArray());
        var operation=Guid.NewGuid();http.DefaultRequestHeaders.Add("Idempotency-Key",operation.ToString());using(var response=await http.PostAsJsonAsync(LearningCatalogueAdministrationExtensions.Route,request))Assert.Equal(HttpStatusCode.NoContent,response.StatusCode);
        await using var db=f.Groups.Database.OpenAccounts();var stored=await f.Reader(db,actor).ReadPublicationAsync();Assert.Equal(p.Revision,stored.Publication!.Revision);Assert.Equal(p.Skills.OrderBy(x=>x.Id),stored.Publication.Skills);
        using(var response=await http.PostAsJsonAsync(LearningCatalogueAdministrationExtensions.Route,request))Assert.Equal(HttpStatusCode.Conflict,response.StatusCode);
        http.DefaultRequestHeaders.Remove("Idempotency-Key");http.DefaultRequestHeaders.Add("Idempotency-Key",Guid.NewGuid().ToString());
        using(var response=await http.PostAsJsonAsync(LearningCatalogueAdministrationExtensions.Route,request with {Revision=Guid.NewGuid()}))Assert.Equal(HttpStatusCode.Conflict,response.StatusCode);
        Assert.Equal(p.Revision,(await f.Reader(db,actor).ReadPublicationAsync()).Publication!.Revision);
    }
    [LocalPostgresFact]
    public async Task CataloguePublicationHttpCannotUseAdminPreflightAsProductApprovalOrWriteAuthority()
    {
        await using var f=await Fixture.Create();var actor=await f.Groups.SeedAsync("learning");await using var app=await AdminHost(f,actor,false);using var http=app.GetTestClient();http.DefaultRequestHeaders.Authorization=new("Bearer","confirmed-"+actor.Subject);http.DefaultRequestHeaders.Add("Idempotency-Key",Guid.NewGuid().ToString());var p=Publication();
        var request=new LearningCataloguePublishRequest(p.Revision,null,"CLIENT_CANNOT_APPROVE_PRODUCT",p.Categories.Select(x=>new LearningCatalogueCategoryInput(x.Id,x.Name)).ToArray(),p.Skills.Select(x=>new LearningCatalogueSkillInput(x.Id,x.CategoryId,x.Name,x.Approved,x.Status)).ToArray());
        using var response=await http.PostAsJsonAsync(LearningCatalogueAdministrationExtensions.Route,request);Assert.Equal(HttpStatusCode.Forbidden,response.StatusCode);
        await using var db=f.Groups.Database.OpenAccounts();Assert.Equal(LearningCatalogueOutcome.Unavailable,(await f.Reader(db,actor).ReadPublicationAsync()).Outcome);
        await using var owner=new LearningCatalogueDbContext(f.Options);Assert.Equal(0,await owner.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM andril_learning.skill_catalogue_publications").SingleAsync());
    }
}
