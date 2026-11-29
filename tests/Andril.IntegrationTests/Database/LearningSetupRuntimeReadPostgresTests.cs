using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Andril.API.Controllers.Learning;
using Andril.Common.Accounts.Profiles;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Common;
using Andril.Persistence.Repositories.Learning;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using Basis=Andril.IntegrationTests.Database.LearningPrivateCvRuntimePostgresTests.Fixture;

namespace Andril.IntegrationTests.Database;

public sealed class LearningSetupRuntimeReadPostgresTests
{
    private sealed class Fixture(Basis basis):IAsyncDisposable
    {
        internal SharedGroupsDatabase Groups=>basis.Groups;
        internal string Role{get;}="learning_setup_read_"+Guid.NewGuid().ToString("N");private bool created;
        internal static async Task<Fixture> Create()
        {
            var f=new Fixture(await Basis.Create());try{await using var db=f.Groups.Database.OpenAccounts();using var q=new NpgsqlCommandBuilder();var name=q.QuoteIdentifier(f.Role);var sql=$"CREATE ROLE {name} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE; GRANT {name} TO CURRENT_USER";await db.Database.ExecuteSqlRawAsync(sql);f.created=true;await db.Database.ExecuteSqlRawAsync(LearningSetupReadRuntimePermissions.GrantSql(f.Role));return f;}catch{await f.DisposeAsync();throw;}
        }
        internal PrivateProfileService Profiles(AccountsDbContext db,SharedGroupsDatabase.Actor actor)=>new(actor,actor,new AccountRepository(db),new PrivateProfileRepository(db),new LearningPrivateCvRuntimePostgresTests.Policies(),TimeProvider.System);
        internal ILearningSetupSnapshotReader Reader(AccountsDbContext db,SharedGroupsDatabase.Actor actor)=>LearningSetupReadPersistence.Create(db,actor,Profiles(db,actor),Role);
        internal async Task Seed(SharedGroupsDatabase.Actor actor,Guid skill,string goal)
        {
            // Privileged fixture provisioning only; runtime role remains SELECT-only.
            await using var db=new LearningDbContext(new DbContextOptionsBuilder<LearningDbContext>().UseNpgsql(Groups.Database.ConnectionString).Options);await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('andril.subject',{actor.Subject.ToString()},true),set_config('andril.account',{actor.Account.ToString()},true),set_config('andril.module','learning',true)");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_learning.learning_skill_selections(id,learning_profile_id,module,skill_id,kind) VALUES({Guid.NewGuid()},{actor.Profile},'learning',{skill},2)");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_learning.learning_personal_goals(id,learning_profile_id,module,text) VALUES({Guid.NewGuid()},{actor.Profile},'learning',{goal})");await tx.CommitAsync();
        }
        public async ValueTask DisposeAsync(){try{await basis.DisposeAsync();}finally{if(created){await using var db=await SocialLifecycleDatabase.OpenMaintenanceAsync();using var q=new NpgsqlCommandBuilder();await using var command=new NpgsqlCommand("DROP ROLE "+q.QuoteIdentifier(Role),db);await command.ExecuteNonQueryAsync();}}}
    }
    [LocalPostgresFact]
    public async Task InitialEmptyPreferencesReadUsesDurableRevisionWithoutCatalogueOrCompletionPrerequisite()
    {
        await using var f=await Fixture.Create();var actor=await f.Groups.SeedAsync("learning");await using var db=f.Groups.Database.OpenAccounts();var first=await f.Reader(db,actor).ReadAsync();Assert.Equal(LearningSetupReadState.Available,first.State);Assert.Empty(first.Snapshot!.Goals);Assert.Empty(first.Snapshot.Selections);Assert.True(LearningSetupRevision.TryParse(first.StorageRevision,out _));Assert.Equal(first.StorageRevision,(await f.Reader(db,actor).ReadAsync()).StorageRevision);
    }
    [LocalPostgresFact]
    public async Task ActualHttpReturnsOnlyCurrentOwnersStoredSkillsGoalsAndRevision()
    {
        await using var f=await Fixture.Create();var a=await f.Groups.SeedAsync("learning");var b=await f.Groups.SeedAsync("learning");var skill=Guid.NewGuid();await f.Seed(a,skill,"PRIVATE_OWNER_GOAL");await f.Seed(b,Guid.NewGuid(),"FOREIGN_GOAL");using var host=new SharedGroupsHttpHost(f.Groups,learningSetupReadRole:f.Role);using var http=host.CreateClient(new(){BaseAddress=new Uri("https://localhost")});const string route="/api/v1/learning/setup";
        Assert.Equal(HttpStatusCode.Unauthorized,(await http.GetAsync(route)).StatusCode);http.DefaultRequestHeaders.Authorization=new("Bearer","unconfirmed-"+a.Subject);Assert.Equal(HttpStatusCode.Forbidden,(await http.GetAsync(route)).StatusCode);http.DefaultRequestHeaders.Authorization=new("Bearer","confirmed-"+a.Subject);
        using var response=await http.GetAsync(route);Assert.Equal(HttpStatusCode.OK,response.StatusCode);Assert.True(response.Headers.CacheControl!.NoStore);var body=await response.Content.ReadAsStringAsync();var dto=JsonSerializer.Deserialize<LearningSetupResponse>(body,new JsonSerializerOptions(JsonSerializerDefaults.Web))!;Assert.Equal(skill,Assert.Single(dto.LearningSkills));Assert.Equal("PRIVATE_OWNER_GOAL",Assert.Single(dto.Goals).Text);Assert.DoesNotContain("FOREIGN_GOAL",body);Assert.DoesNotContain(a.Account.ToString(),body);Assert.DoesNotContain(a.Profile.ToString(),body);
        // No mutation or Home completion route is activated by this read-only opt-in.
        Assert.Equal(HttpStatusCode.NotFound,(await http.PostAsJsonAsync(route+"/goals",new{expectedRevision=dto.Revision,text="forbidden write"})).StatusCode);Assert.Equal(HttpStatusCode.NotFound,(await http.GetAsync("/api/learning/home")).StatusCode);
    }
    [LocalPostgresFact]
    public async Task CurrentLifecycleAndModuleDenialPreventsReleaseWithoutDeletingPreferences()
    {
        await using var f=await Fixture.Create();var a=await f.Groups.SeedAsync("learning");await f.Seed(a,Guid.NewGuid(),"PRESERVED_GOAL");await using var db=f.Groups.Database.OpenAccounts();var before=await f.Reader(db,a).ReadAsync();
        foreach(var actor in new[]{await f.Groups.SeedAsync("hobbies"),await f.Groups.SeedAsync("learning",active:false),await f.Groups.SeedAsync("learning",minor:true)})Assert.Equal(LearningSetupReadState.Denied,(await f.Reader(db,actor).ReadAsync()).State);
        await using(var tx=await db.Database.BeginTransactionAsync()){await Basis.Bind(db,a);await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_identity.account_module_lifecycles SET state='inactive',revision=revision+1,state_changed_at_utc=clock_timestamp() WHERE account_id={a.Account} AND module='learning'");await tx.CommitAsync();}
        Assert.Equal(LearningSetupReadState.Denied,(await f.Reader(db,a).ReadAsync()).State);
        await using(var tx=await db.Database.BeginTransactionAsync()){await Basis.Bind(db,a);await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_identity.account_module_lifecycles SET state='active',revision=revision+1,state_changed_at_utc=clock_timestamp() WHERE account_id={a.Account} AND module='learning'");await tx.CommitAsync();}
        var restored=await f.Reader(db,a).ReadAsync();Assert.Equal(before.StorageRevision,restored.StorageRevision);Assert.Equal("PRESERVED_GOAL",Assert.Single(restored.Snapshot!.Goals).Text);
    }
    [LocalPostgresFact]
    public async Task CancellationReleasesTransactionAndRestrictedReaderCannotWriteOrReadIdentity()
    {
        await using var f=await Fixture.Create();var actor=await f.Groups.SeedAsync("learning");await using var db=f.Groups.Database.OpenAccounts();using var cancel=new CancellationTokenSource();cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>f.Reader(db,actor).ReadAsync(cancel.Token));Assert.Null(db.Database.CurrentTransaction);Assert.Equal(LearningSetupReadState.Available,(await f.Reader(db,actor).ReadAsync()).State);
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);await Basis.Bind(db,actor);await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('role',{f.Role},true)");
        Assert.True(await db.Database.SqlQueryRaw<bool>("SELECT row_security_active('andril_learning.learning_profile_revisions') AND row_security_active('andril_learning.learning_skill_selections') AND row_security_active('andril_learning.learning_personal_goals') AND NOT(SELECT rolsuper OR rolbypassrls FROM pg_roles WHERE rolname=current_user) AS \"Value\"").SingleAsync());
        Assert.False(await db.Database.SqlQueryRaw<bool>("SELECT has_table_privilege(current_user,'andril_learning.learning_profile_revisions','INSERT') OR has_table_privilege(current_user,'andril_learning.learning_skill_selections','UPDATE') OR has_table_privilege(current_user,'andril_learning.learning_personal_goals','DELETE') AS \"Value\"").SingleAsync());await tx.CreateSavepointAsync("denial");var error=await Assert.ThrowsAsync<PostgresException>(()=>db.Database.ExecuteSqlRawAsync("SELECT * FROM andril_identity.accounts"));Assert.Equal("42501",error.SqlState);await tx.RollbackToSavepointAsync("denial");
    }
}
