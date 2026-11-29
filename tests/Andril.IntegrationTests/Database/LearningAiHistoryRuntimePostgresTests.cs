using System.Data;
using Andril.AI.ChatBox;
using Andril.AI.Interfaces;
using Andril.AI.Persistence;
using Andril.Common.Accounts.Profiles;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.AI;
using Andril.Persistence.Repositories.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;
using Basis = Andril.IntegrationTests.Database.LearningPrivateCvRuntimePostgresTests.Fixture;

namespace Andril.IntegrationTests.Database;

public sealed class LearningAiHistoryRuntimePostgresTests
{
    private sealed class Fixture(Basis basis) : IAsyncDisposable
    {
        internal SharedGroupsDatabase Groups => basis.Groups;
        internal string Role { get; } = "ai_history_" + Guid.NewGuid().ToString("N");
        private bool created;
        internal static async Task<Fixture> Create()
        {
            var f = new Fixture(await Basis.Create());
            try
            {
                await using var db = new LearningAiDbContext(new DbContextOptionsBuilder<LearningAiDbContext>().UseNpgsql(f.Groups.Database.ConnectionString,
                    p => p.MigrationsHistoryTable(LearningAiDbContext.HistoryTable, LearningAiDbContext.Schema)).Options);
                await db.Database.MigrateAsync();
                using var q = new NpgsqlCommandBuilder(); var role = q.QuoteIdentifier(f.Role);
                var sql = $"CREATE ROLE {role} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE; GRANT {role} TO CURRENT_USER";
                await db.Database.ExecuteSqlRawAsync(sql); f.created = true;
                await db.Database.ExecuteSqlRawAsync(LearningAiHistoryRuntimePermissions.GrantSql(f.Role));
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }
        internal IAiPrivateHistoryRepository Reader(AccountsDbContext db, SharedGroupsDatabase.Actor actor) =>
            LearningAiHistoryPersistence.Create(db, actor, new PrivateProfileService(actor, actor, new AccountRepository(db),
                new PrivateProfileRepository(db), new LearningPrivateCvRuntimePostgresTests.Policies(), TimeProvider.System), Role);
        internal static AiAuthorizedActor Identity(SharedGroupsDatabase.Actor a) => new(a.Account, a.Profile, AiModule.Learning);
        internal async Task<Guid> Seed(SharedGroupsDatabase.Actor actor, bool deleted = false, bool expired = false)
        {
            await using var db = Groups.Database.OpenAccounts(); await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await Basis.Bind(db, actor);
            await using var ai = new LearningAiDbContext(new DbContextOptionsBuilder<LearningAiDbContext>().UseNpgsql(db.Database.GetDbConnection()).Options);
            await ai.Database.UseTransactionAsync(tx.GetDbTransaction()); var now = DateTimeOffset.UtcNow.AddMinutes(-1);
            if (expired) now = now.AddDays(-15);
            var op = Guid.NewGuid(); var owner = Identity(actor); var c = AiConversationEntity.CreateForFirstUserMessage(owner, op, now);
            ai.Add(c); ai.Add(AiMessageEntity.CreateUserMessage(c, owner, op, "PRIVATE-OWNER-HISTORY", now));
            // Match real persistence: establish the user message's sequence before its reply.
            // Both saves remain in this one transaction and roll back together on failure.
            await ai.SaveChangesAsync();
            ai.Add(AiMessageEntity.CreateAssistantMessage(c, owner, op, "PRIVATE-ASSISTANT-HISTORY", now.AddSeconds(1)));
            if (deleted) c.MarkDeleted(now.AddSeconds(2));
            await ai.SaveChangesAsync();
            // Verify fixture ordering independently of the production reader's fail-closed checks.
            var roles = await ai.Set<AiMessageEntity>().AsNoTracking().Where(m => m.ConversationId == c.Id)
                .OrderBy(m => EF.Property<long>(m, "StoreSequence")).Select(m => m.Role).ToListAsync();
            Assert.Equal(new[] { AiStoredMessageRole.User, AiStoredMessageRole.Assistant }, roles);
            await tx.CommitAsync(); return c.Id;
        }
        public async ValueTask DisposeAsync()
        {
            var failures = new List<Exception>();
            try
            {
                if (created)
                {
                    await using var db = Groups.Database.OpenAccounts(); using var q = new NpgsqlCommandBuilder(); var role = q.QuoteIdentifier(Role);
                    var sql = $"""
                        REVOKE ALL PRIVILEGES ON andril_ai.conversations,andril_ai.messages FROM {role};
                        REVOKE ALL PRIVILEGES ON SCHEMA andril_ai,andril_learning FROM {role};
                        REVOKE EXECUTE ON FUNCTION andril_learning.scope_visible(uuid,text),andril_learning.lock_cv_owner(uuid,uuid) FROM {role};
                        DROP ROLE {role};
                        """;
                    await db.Database.ExecuteSqlRawAsync(sql);
                }
            }
            catch (Exception error) { failures.Add(error); }
            try
            {
                // This test adds the production AI schema to the independently provisioned
                // disposable database. Remove its owned objects before the basis drops its role.
                await using var db = Groups.Database.OpenAccounts();
                await db.Database.ExecuteSqlRawAsync("DROP SCHEMA IF EXISTS andril_ai CASCADE");
            }
            catch (Exception error) { failures.Add(error); }
            try { await basis.DisposeAsync(); }
            catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) throw new AggregateException("Disposable history fixture cleanup failed.", failures);
        }
    }

    [LocalPostgresFact]
    public async Task ProductionHistoryReadsOnlyOwnedActiveRecordsAndChronologicalMessages()
    {
        await using var f = await Fixture.Create(); var owner = await f.Groups.SeedAsync("learning"); var foreign = await f.Groups.SeedAsync("learning");
        var id = await f.Seed(owner); var other = await f.Seed(foreign); await f.Seed(owner, deleted: true); await f.Seed(owner, expired: true);
        await using var db = f.Groups.Database.OpenAccounts(); var reader = f.Reader(db, owner); var actor = Fixture.Identity(owner);
        var list = await reader.ReadAsync(actor, null, 10, false); Assert.Equal(AiPrivateHistoryOutcome.Available, list.Outcome);
        Assert.Equal(id, Assert.Single(list.Conversations!.Items).ConversationId);
        var history = await reader.ReadAsync(actor, id, 10, true); Assert.Equal(AiPrivateHistoryOutcome.Available, history.Outcome);
        Assert.Equal(new[] { "user", "assistant" }, history.Messages!.Items.Select(m => m.Role));
        Assert.Equal(new[] { "PRIVATE-OWNER-HISTORY", "PRIVATE-ASSISTANT-HISTORY" }, history.Messages.Items.Select(m => m.Text));
        Assert.Equal(AiPrivateHistoryOutcome.Denied, (await reader.ReadAsync(actor, other, 10, true)).Outcome);
        Assert.Equal(AiPrivateHistoryOutcome.Denied, (await reader.ReadAsync(Fixture.Identity(foreign), id, 10, true)).Outcome);
        Assert.Equal(list.Conversations.Items[0].ExpiresAtUtc, history.Conversations!.Items[0].ExpiresAtUtc);
    }

    [LocalPostgresFact]
    public async Task LifecycleRevocationDeniesReadAndPreservesPersistedHistory()
    {
        await using var f = await Fixture.Create(); var owner = await f.Groups.SeedAsync("learning"); var id = await f.Seed(owner);
        await using var db = f.Groups.Database.OpenAccounts(); var reader = f.Reader(db, owner); var actor = Fixture.Identity(owner);
        Assert.Equal(AiPrivateHistoryOutcome.Available, (await reader.ReadAsync(actor, id, 10, true)).Outcome);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await Basis.Bind(db, owner);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_identity.account_module_lifecycles SET state='inactive',revision=revision+1,state_changed_at_utc=clock_timestamp() WHERE account_id={owner.Account} AND module='learning'");
            await tx.CommitAsync();
        }
        Assert.Equal(AiPrivateHistoryOutcome.Denied, (await reader.ReadAsync(actor, id, 10, true)).Outcome);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await Basis.Bind(db, owner);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_identity.account_module_lifecycles SET state='active',revision=revision+1,state_changed_at_utc=clock_timestamp() WHERE account_id={owner.Account} AND module='learning'");
            await tx.CommitAsync();
        }
        Assert.Equal(2, (await reader.ReadAsync(actor, id, 10, true)).Messages!.Items.Count);
    }

    [LocalPostgresFact]
    public async Task CrossModuleAndCancelledReadsNeverReleasePrivateHistory()
    {
        await using var f = await Fixture.Create(); var owner = await f.Groups.SeedAsync("learning"); var id = await f.Seed(owner);
        await using var db = f.Groups.Database.OpenAccounts(); var reader = f.Reader(db, owner);
        Assert.Equal(AiPrivateHistoryOutcome.Available, (await reader.ReadAsync(Fixture.Identity(owner), id, 10, true)).Outcome);
        Assert.Equal(AiPrivateHistoryOutcome.Denied, (await reader.ReadAsync(Fixture.Identity(owner) with { Module = AiModule.Hobbies }, id, 10, true)).Outcome);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(Fixture.Identity(owner), id, 10, true, cts.Token));
        var after = await reader.ReadAsync(Fixture.Identity(owner), id, 10, true);
        Assert.Equal(AiPrivateHistoryOutcome.Available, after.Outcome);
        Assert.NotNull(after.Messages); Assert.Equal(2, after.Messages.Items.Count);
    }

    [LocalPostgresFact]
    public async Task RuntimeWritePrivilegesAreAbsentAndUnexpectedGrantDeniesComposition()
    {
        await using var f = await Fixture.Create(); var owner = await f.Groups.SeedAsync("learning"); var id = await f.Seed(owner);
        await using var db = f.Groups.Database.OpenAccounts(); var reader = f.Reader(db, owner);
        Assert.Equal(AiPrivateHistoryOutcome.Available, (await reader.ReadAsync(Fixture.Identity(owner), id, 10, true)).Outcome);
        var allowed = await db.Database.SqlQuery<bool>($"SELECT has_table_privilege({f.Role},'andril_ai.conversations','INSERT,UPDATE,DELETE,TRUNCATE') AS \"Value\"").SingleAsync();
        Assert.False(allowed);
        using var q = new NpgsqlCommandBuilder(); var grant = "GRANT UPDATE ON andril_ai.messages TO " + q.QuoteIdentifier(f.Role);
        await db.Database.ExecuteSqlRawAsync(grant);
        Assert.Equal(AiPrivateHistoryOutcome.Denied, (await reader.ReadAsync(Fixture.Identity(owner), id, 10, true)).Outcome);
    }
}
