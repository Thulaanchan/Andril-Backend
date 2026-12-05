using System.Security.Claims;
using Andril.AI.ChatBox;
using Andril.AI.Interfaces;
using Andril.API.Authorization.Social;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Andril.IntegrationTests.Database;

// Invoked by the existing mandatory provider/local session regression. The
// database, restricted login, session registry and ownership rows are real;
// only the external provider observation is a controlled test dependency.
internal static class SocialContextualConversationOwnershipPostgresChecks
{
    internal static async Task RunAsync()
    {
        await using var fixture = await FinancialAuthorityDatabase.Create();
        await using (var social = new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql(fixture.MigrationConnection, o => o.MigrationsHistoryTable(
                SocialDbContextFactory.MigrationsHistoryTableName, SocialDbContext.Schema)).Options))
            await social.Database.MigrateAsync();
        await using (var runtime = new SocialRuntimeDbContext(new DbContextOptionsBuilder<SocialRuntimeDbContext>()
            .UseNpgsql(fixture.MigrationConnection).Options))
            await runtime.GetService<IMigrator>().MigrateAsync("20261202040300_SocialContextualAiRuntimeAuthority");

        var profileA = Guid.NewGuid();
        var profileB = Guid.NewGuid();
        foreach (var pair in new[] { (fixture.AccountA,fixture.SubjectA,profileA), (fixture.AccountB,fixture.SubjectB,profileB) })
            await fixture.Sql(fixture.MigrationConnection, """
                BEGIN;
                SELECT set_config('andril.account',@p0::text,true),set_config('andril.subject',@p1::text,true);
                INSERT INTO andril_identity.private_module_profiles(id,account_id,module,created_at_utc)
                    VALUES(@p2,@p0,'social',clock_timestamp());
                INSERT INTO andril_identity.account_demographics(account_id,date_of_birth,gender,created_at_utc,updated_at_utc)
                    VALUES(@p0,current_date-interval '28 years','fixture',clock_timestamp(),clock_timestamp());
                INSERT INTO andril_identity.account_starter_memberships(account_id,module,activated_at_utc,social_opt_in_at_utc)
                    VALUES(@p0,'social',clock_timestamp(),clock_timestamp());
                INSERT INTO andril_identity.account_module_lifecycles(account_id,module,state,revision)
                    VALUES(@p0,'social','active',1);
                COMMIT;
                """, pair.Item1,pair.Item2,pair.Item3);
        await fixture.Sql(fixture.MigrationConnection, SocialContextualConversationOwnershipSchema.CreateSql);
        await fixture.Sql(fixture.MigrationConnection, $"""
            GRANT USAGE ON SCHEMA andril_social,andril_social_ai TO "{fixture.ReaderRole}";
            GRANT EXECUTE ON FUNCTION andril_social.social_safety_lock(),
                andril_social_ai.read_social_contextual_actor_state(uuid),
                andril_social_ai.create_self_context(uuid,uuid,uuid,uuid,uuid,uuid),
                andril_social_ai.read_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid),
                andril_social_ai.close_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid) TO "{fixture.ReaderRole}";
            """);

        var a = new AiAuthorizedActor(fixture.AccountA,profileA,AiModule.Social);
        var b = new AiAuthorizedActor(fixture.AccountB,profileB,AiModule.Social);
        var owner = Authority(fixture.SubjectA,fixture.SessionA);
        var foreign = Authority(fixture.SubjectB,fixture.SessionB);
        await using var db = new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql(fixture.ReaderConnection).Options);
        var request = Guid.NewGuid();
        Assert.Null(await owner.CreateAsync(db,a,fixture.SessionA,request));
        Andril.AI.Policies.AiConsentReference reference;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.True(await db.Database.SqlQueryRaw<bool>("""
                SELECT NOT has_table_privilege(current_user,'andril_social_ai.self_context_ownership','SELECT,INSERT,UPDATE,DELETE')
                    AND NOT has_function_privilege(current_user,
                        'andril_social_ai.self_context_actor_current(uuid,uuid,uuid,uuid,uuid)','EXECUTE') AS "Value"
                """).SingleAsync());
            Assert.Null(await owner.CreateAsync(db,b,fixture.SessionA,request));
            Assert.Null(await owner.CreateAsync(db,a with { Module=AiModule.Learning },fixture.SessionA,request));
            Assert.Null(await owner.CreateAsync(db,a,fixture.SessionB,request));
            reference = Assert.IsType<Andril.AI.Policies.AiConsentReference>(
                await owner.CreateAsync(db,a,fixture.SessionA,request));
            Assert.NotEqual(request,reference.Operation.ConversationId);
            Assert.NotEqual(request,reference.Operation.OperationId);
            Assert.Equal(reference,await owner.CreateAsync(db,a,fixture.SessionA,request));
            Assert.Null(await owner.CreateAsync(db,a,fixture.SessionA,Guid.NewGuid()));
            Assert.NotNull(await owner.ReadScopeAsync(db,reference,default));
            Assert.Null(await owner.ReadScopeAsync(db,reference with
                { Operation=reference.Operation with { ConversationId=Guid.NewGuid() } },default));
            Assert.Null(await owner.ReadScopeAsync(db,reference with
                { Operation=reference.Operation with { OperationId=Guid.NewGuid() } },default));
            Assert.Null(await foreign.ReadScopeAsync(db,reference with
                { Operation=reference.Operation with { Actor=b },SessionEpoch=fixture.SessionB },default));
            Assert.Null(await owner.ReadInteractionAsync(db,Guid.NewGuid(),default));
            await tx.CommitAsync();
        }
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.True(await owner.CloseAsync(db,reference));
            Assert.Null(await owner.ReadScopeAsync(db,reference,default));
            Assert.Null(await owner.CreateAsync(db,a,fixture.SessionA,request));
            reference = Assert.IsType<Andril.AI.Policies.AiConsentReference>(
                await owner.CreateAsync(db,a,fixture.SessionA,Guid.NewGuid()));
            await tx.CommitAsync();
        }

        await fixture.Sql(fixture.MigrationConnection, """
            UPDATE andril_identity.account_module_lifecycles
            SET state='inactive',revision=revision+1 WHERE account_id=@p0 AND module='social'
            """,fixture.AccountA);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.Null(await owner.ReadScopeAsync(db,reference,default));
            Assert.Null(await owner.CreateAsync(db,a,fixture.SessionA,Guid.NewGuid()));
            await tx.RollbackAsync();
        }
        await fixture.Sql(fixture.MigrationConnection, """
            UPDATE andril_identity.account_module_lifecycles
            SET state='active',revision=revision+1 WHERE account_id=@p0 AND module='social'
            """,fixture.AccountA);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.Null(await owner.ReadScopeAsync(db,reference,default));
            reference = Assert.IsType<Andril.AI.Policies.AiConsentReference>(
                await owner.CreateAsync(db,a,fixture.SessionA,Guid.NewGuid()));
            await tx.CommitAsync();
        }
        Assert.Equal(2L,await fixture.SessionEvent(fixture.A,"revoke",1));
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.Null(await owner.ReadScopeAsync(db,reference,default));
            Assert.Null(await owner.CreateAsync(db,a,fixture.SessionA,Guid.NewGuid()));
            await tx.RollbackAsync();
        }
    }

    private static PostgresSocialContextualConversationOwnership Authority(Guid subject,Guid session)
    {
        var user = new CurrentUser(subject);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("sub",subject.ToString("D")),
                new Claim("session_id",session.ToString("D")),
                new Claim("exp",DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()
                    .ToString(System.Globalization.CultureInfo.InvariantCulture))
            },"fixture"))
        };
        var sessions = new SocialContextualSessionAuthority(user,new ConfirmedIdentity(subject),
            new HttpContextAccessor { HttpContext=context },TimeProvider.System,new ProviderFixture(subject,session));
        return new(user,sessions);
    }

    private sealed class CurrentUser(Guid subject) : ICurrentUser
    { public Guid? UserId => subject; public bool IsAuthenticated => true; }

    private sealed class ConfirmedIdentity(Guid subject) : IOnboardingIdentity
    { public bool IsConfirmedFor(Guid candidate) => candidate==subject; }

    private sealed class ProviderFixture(Guid subject,Guid session) : IProviderCurrentSessionReader
    {
        public Task<ProviderCurrentSession> ReadAsync(Guid requestedSubject,Guid requestedSession,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new ProviderCurrentSession(subject,session,
                requestedSubject==subject && requestedSession==session,DateTimeOffset.UtcNow.AddMinutes(3),"fixture-ownership"));
        }
    }
}
