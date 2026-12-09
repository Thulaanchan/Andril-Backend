using Andril.API.Integrations.RTC;
using Andril.Communication.Interfaces;
using Andril.Persistence.Deployment;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Communication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class IncomingCallsPostgresTests
{
    [LocalPostgresFact]
    public async Task IncomingCalls_AreRecipientScopedPagedAndRecheckedAfterStateChanges()
    {
        await using var fixture = await WorkstreamBRestrictedRolePostgresTests.RestrictedFixture.CreateAsync();
        var entitlementSql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "install-canonical-entitlements.sql"));
        await DatabaseDeploymentPlan.DeployAllAsync(fixture.OwnerConnection, entitlementSql);

        var caller = new Actor(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var recipient = new Actor(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var outsider = new Actor(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var otherModule = new Actor(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var now = DateTimeOffset.UtcNow;
        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_identity.accounts(id,supabase_user_id,created_at_utc,updated_at_utc)
            VALUES ('{caller.Account}','{caller.Subject}','{now:O}','{now:O}'),
                   ('{recipient.Account}','{recipient.Subject}','{now:O}','{now:O}'),
                   ('{outsider.Account}','{outsider.Subject}','{now:O}','{now:O}'),
                   ('{otherModule.Account}','{otherModule.Subject}','{now:O}','{now:O}');
            INSERT INTO andril_identity.private_module_profiles(id,account_id,module,created_at_utc)
            VALUES ('{caller.Profile}','{caller.Account}','social','{now:O}'),
                   ('{recipient.Profile}','{recipient.Account}','social','{now:O}'),
                   ('{outsider.Profile}','{outsider.Account}','social','{now:O}'),
                   ('{otherModule.Profile}','{otherModule.Account}','learning','{now:O}');
            INSERT INTO andril_identity.account_starter_memberships(account_id,module,activated_at_utc,social_opt_in_at_utc)
            VALUES ('{caller.Account}','social','{now:O}','{now:O}'),
                   ('{recipient.Account}','social','{now:O}','{now:O}'),
                   ('{outsider.Account}','social','{now:O}','{now:O}'),
                   ('{otherModule.Account}','learning','{now:O}',NULL);
            """);
        await fixture.ExecOwnerAsync($"""
            BEGIN;
            CREATE POLICY fixture_lifecycle_seed ON andril_identity.account_module_lifecycles
                FOR INSERT TO CURRENT_USER WITH CHECK (
                    (account_id,module) IN (('{caller.Account}','social'),('{recipient.Account}','social'),
                    ('{outsider.Account}','social'),('{otherModule.Account}','learning'))
                    AND state='active' AND revision=1);
            INSERT INTO andril_identity.account_module_lifecycles(account_id,module,state,revision)
            VALUES ('{caller.Account}','social','active',1),('{recipient.Account}','social','active',1),
                   ('{outsider.Account}','social','active',1),('{otherModule.Account}','learning','active',1);
            DROP POLICY fixture_lifecycle_seed ON andril_identity.account_module_lifecycles;
            COMMIT;
            GRANT USAGE ON SCHEMA andril_chat TO "{fixture.RuntimeRole}","{fixture.IssuerRole}";
            GRANT EXECUTE ON FUNCTION
                andril_chat.create_or_get_conversation(uuid,text,uuid,uuid,uuid),
                andril_chat.create_call_session(uuid,varchar,uuid,varchar,varchar,uuid,uuid,uuid,timestamptz),
                andril_chat.transition_call_session(uuid,bigint,varchar,timestamptz),
                andril_chat.list_incoming_call_candidates(uuid,text,uuid,timestamptz,uuid,integer),
                andril_chat.read_incoming_call(uuid,text,uuid,uuid)
                TO "{fixture.RuntimeRole}";
            GRANT EXECUTE ON FUNCTION andril_chat.issue_operation_grant(
                text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint)
                TO "{fixture.IssuerRole}";
            """);

        var conversation = Guid.NewGuid();
        await using var runtime = new NpgsqlConnection(fixture.RuntimeConnection);
        await runtime.OpenAsync();
        await using (var tx = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueAsync(fixture, runtime, tx, caller,
                new("create_direct", caller.Subject, "social", caller.Profile, conversation, recipient.Profile));
            await BindAsync(runtime, tx, grant, caller, "social");
            Assert.True(await ScalarAsync<bool>(runtime, tx,
                $"SELECT andril_chat.create_or_get_conversation('{caller.Subject}','social','{conversation}','{caller.Profile}','{recipient.Profile}')"));
            await tx.CommitAsync();
        }

        var callIds = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < callIds.Length; i++)
        {
            var call = callIds[i]; var created = now.AddSeconds(i);
            await using (var tx = await runtime.BeginTransactionAsync())
            {
                var grant = await IssueAsync(fixture, runtime, tx, caller,
                    new("create_call", caller.Subject, "social", caller.Profile, conversation, call));
                await BindAsync(runtime, tx, grant, caller, "social");
                Assert.True(await ScalarAsync<bool>(runtime, tx,
                    $"SELECT andril_chat.create_call_session('{call}','social','{conversation}','audio','room-{call:N}','{caller.Subject}','{caller.Profile}','{recipient.Profile}','{created:O}')"));
                await tx.CommitAsync();
            }
            await using (var ring = await runtime.BeginTransactionAsync())
            {
                var grant = await IssueAsync(fixture, runtime, ring, caller,
                    new("transition_call", caller.Subject, "social", caller.Profile, conversation, call, "ringing"));
                await BindAsync(runtime, ring, grant, caller, "social");
                Assert.True(await ScalarAsync<bool>(runtime, ring,
                    $"SELECT andril_chat.transition_call_session('{call}',1,'ringing','{created:O}')"));
                await ring.CommitAsync();
            }
        }

        Assert.True(await ScalarAsync<bool>(runtime, null, $"SELECT current_user='{fixture.RuntimeRole}'"));
        var directDenied = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync<long>(runtime, null,
            "SELECT count(*) FROM andril_chat.call_sessions"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, directDenied.SqlState);
        var grantDenied = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync<Guid>(runtime, null,
            $"SELECT andril_chat.issue_operation_grant('list','{recipient.Subject}','{recipient.Account}','social','{recipient.Profile}',NULL,NULL,NULL,NULL,NULL,pg_backend_pid(),txid_current())"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, grantDenied.SqlState);

        var pageOne = await DiscoverAsync(fixture, runtime, recipient, "social", null, null, 2);
        Assert.Equal(2, pageOne.Count);
        Assert.Equal(pageOne.OrderBy(x => x.Created).ThenBy(x => x.Call).Select(x => x.Call), pageOne.Select(x => x.Call));
        var pageTwo = await DiscoverAsync(fixture, runtime, recipient, "social", pageOne[^1].Created, pageOne[^1].Call, 2);
        Assert.Single(pageTwo);
        Assert.DoesNotContain(pageTwo[0].Call, pageOne.Select(x => x.Call));
        Assert.Empty(await DiscoverAsync(fixture, runtime, otherModule, "learning", null, null, 10));
        Assert.Empty(await DiscoverAsync(fixture, runtime, outsider, "social", null, null, 10));
        Assert.Empty(await DiscoverAsync(fixture, runtime, recipient with { Profile = caller.Profile }, "social", null, null, 10));

        // Race an authorized read against a state transition, then require terminal exclusion.
        var terminal = pageOne[0];
        var race = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readTask = Task.Run(async () =>
        {
            await race.Task;
            return await ReadIncomingAsync(fixture, runtime, recipient, terminal.Call, conversation, caller.Profile);
        });
        var transitionTask = Task.Run(async () =>
        {
            await race.Task;
            await using var otherRuntime = new NpgsqlConnection(fixture.RuntimeConnection);
            await otherRuntime.OpenAsync();
            await using var transition = await otherRuntime.BeginTransactionAsync();
            var grant = await IssueAsync(fixture, otherRuntime, transition, caller,
                new("transition_call", caller.Subject, "social", caller.Profile, conversation, terminal.Call, "ended"));
            await BindAsync(otherRuntime, transition, grant, caller, "social");
            var changed = await ScalarAsync<bool>(otherRuntime, transition,
                $"SELECT andril_chat.transition_call_session('{terminal.Call}',2,'ended',clock_timestamp())");
            await transition.CommitAsync();
            return changed;
        });
        race.SetResult();
        await Task.WhenAll(readTask, transitionTask);
        Assert.True(transitionTask.Result);
        Assert.False(await ReadIncomingAsync(fixture, runtime, recipient, terminal.Call, conversation, caller.Profile));
        Assert.False(await ReadIncomingAsync(fixture, runtime, caller, terminal.Call, conversation, recipient.Profile));
        Assert.False(await ReadIncomingAsync(fixture, runtime, recipient, Guid.NewGuid(), conversation, caller.Profile));
        Assert.DoesNotContain(terminal.Call,
            (await DiscoverAsync(fixture, runtime, recipient, "social", null, null, 10)).Select(x => x.Call));
    }

    [LocalPostgresFact]
    public async Task IncomingCallMigration_RollsBackAndReappliesOnPostgres()
    {
        await using var fixture = await WorkstreamBRestrictedRolePostgresTests.RestrictedFixture.CreateAsync();
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "install-canonical-entitlements.sql"));
        await DatabaseDeploymentPlan.DeployAllAsync(fixture.OwnerConnection, sql);
        await using var db = new MessagingStoreDbContext(new DbContextOptionsBuilder<MessagingStoreDbContext>().UseNpgsql(fixture.OwnerConnection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261203040000_MessagingOperationGrants");
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT to_regprocedure('andril_chat.list_incoming_call_candidates(uuid,text,uuid,timestamptz,uuid,integer)') IS NOT NULL"));
        await db.Database.MigrateAsync();
        Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT to_regprocedure('andril_chat.list_incoming_call_candidates(uuid,text,uuid,timestamptz,uuid,integer)') IS NOT NULL AND to_regprocedure('andril_chat.read_incoming_call(uuid,text,uuid,uuid)') IS NOT NULL"));
    }

    [Fact]
    public void IncomingCallCursor_IsOpaqueAndBoundToSubjectModuleAndProfile()
    {
        var codec = new IncomingCallCursorCodec(new EphemeralDataProtectionProvider());
        var subject = Guid.NewGuid(); var profile = Guid.NewGuid();
        var position = new IncomingCallPosition(DateTimeOffset.UtcNow, Guid.NewGuid());
        var token = codec.Encode(subject, ChatModule.Social, profile, position);
        Assert.True(codec.TryDecode(token, subject, ChatModule.Social, profile, out var decoded));
        Assert.Equal(position, decoded);
        Assert.False(codec.TryDecode(token, Guid.NewGuid(), ChatModule.Social, profile, out _));
        Assert.False(codec.TryDecode(token, subject, ChatModule.Learning, profile, out _));
        Assert.False(codec.TryDecode(token, subject, ChatModule.Social, Guid.NewGuid(), out _));
        var tampered = token[..^1] + (token[^1] == 'A' ? 'B' : 'A');
        Assert.False(codec.TryDecode(tampered, subject, ChatModule.Social, profile, out _));
        Assert.False(codec.TryDecode("not-a-cursor", subject, ChatModule.Social, profile, out _));
    }

    private sealed record Actor(Guid Account, Guid Subject, Guid Profile);
    private sealed record Candidate(Guid Call, DateTimeOffset Created);

    private static async Task<List<Candidate>> DiscoverAsync(WorkstreamBRestrictedRolePostgresTests.RestrictedFixture f,
        NpgsqlConnection runtime, Actor actor, string module, DateTimeOffset? after, Guid? afterId, int limit)
    {
        await using var tx = await runtime.BeginTransactionAsync();
        var token = await IssueAsync(f, runtime, tx, actor, new("list", actor.Subject, module, actor.Profile, null));
        if (token == Guid.Empty) { await tx.RollbackAsync(); return []; }
        await BindAsync(runtime, tx, token, actor, module);
        await using var cmd = new NpgsqlCommand("SELECT call_id,created_at_utc FROM andril_chat.list_incoming_call_candidates(@subject,@module,@profile,@after,@after_id,@limit)", runtime, tx);
        cmd.Parameters.AddWithValue("subject", actor.Subject); cmd.Parameters.AddWithValue("module", module); cmd.Parameters.AddWithValue("profile", actor.Profile);
        cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.TimestampTz) { Value = after is null ? DBNull.Value : after.Value });
        cmd.Parameters.Add(new NpgsqlParameter("after_id", NpgsqlDbType.Uuid) { Value = afterId is null ? DBNull.Value : afterId.Value });
        cmd.Parameters.AddWithValue("limit", limit);
        var rows = new List<Candidate>(); await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(new(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1)));
        await reader.DisposeAsync(); await tx.CommitAsync(); return rows;
    }

    private static async Task<bool> ReadIncomingAsync(WorkstreamBRestrictedRolePostgresTests.RestrictedFixture f,
        NpgsqlConnection runtime, Actor actor, Guid call, Guid conversation, Guid callerProfile)
    {
        await using var tx = await runtime.BeginTransactionAsync();
        var scope = new ChatOperationGrantScope("read_call", actor.Subject, "social", actor.Profile,
            conversation, call, "incoming", callerProfile.ToString("D"));
        var token = await IssueAsync(f, runtime, tx, actor, scope);
        if (token == Guid.Empty) { await tx.RollbackAsync(); return false; }
        await BindAsync(runtime, tx, token, actor, "social");
        var result = await ScalarAsync<bool>(runtime, tx,
            $"SELECT EXISTS(SELECT 1 FROM andril_chat.read_incoming_call('{actor.Subject}','social','{actor.Profile}','{call}'))");
        await tx.CommitAsync(); return result;
    }

    private static async Task<Guid> IssueAsync(WorkstreamBRestrictedRolePostgresTests.RestrictedFixture f,
        NpgsqlConnection runtime, NpgsqlTransaction tx, Actor actor, ChatOperationGrantScope scope)
    {
        await using var backend = new NpgsqlCommand("SELECT pg_backend_pid(),txid_current()", runtime, tx);
        int pid; long txid;
        await using (var reader = await backend.ExecuteReaderAsync()) { Assert.True(await reader.ReadAsync()); pid = reader.GetInt32(0); txid = reader.GetInt64(1); }
        await using var issuer = new NpgsqlConnection(f.IssuerConnection); await issuer.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT andril_chat.issue_operation_grant(@op,@subject,@account,@module,@profile,
                @conversation,@resource,@resource_text,@resource_aux,@group_id,@pid,@txid)
            """, issuer);
        cmd.Parameters.AddWithValue("op", scope.Operation); cmd.Parameters.AddWithValue("subject", scope.SubjectId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("account", actor.Account); cmd.Parameters.AddWithValue("module", scope.Module ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("profile", scope.ActorProfileId ?? (object)DBNull.Value); cmd.Parameters.AddWithValue("conversation", scope.ConversationId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("resource", scope.ResourceId ?? (object)DBNull.Value); cmd.Parameters.AddWithValue("resource_text", scope.ResourceText ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("resource_aux", scope.ResourceAux ?? (object)DBNull.Value); cmd.Parameters.AddWithValue("group_id", scope.GroupId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("pid", pid); cmd.Parameters.AddWithValue("txid", txid);
        return await cmd.ExecuteScalarAsync() is Guid token ? token : Guid.Empty;
    }

    private static Task BindAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid grant, Actor actor, string module) => ExecAsync(c, t,
        $"SELECT set_config('andril.chat_grant','{grant}',true),set_config('andril.subject','{actor.Subject}',true),set_config('andril.account','{actor.Account}',true),set_config('andril.module','{module}',true),set_config('andril.profile','{actor.Profile}',true)");

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection c, NpgsqlTransaction? t, string sql)
    { await using var cmd = new NpgsqlCommand(sql, c, t); return (T)(await cmd.ExecuteScalarAsync())!; }
    private static async Task ExecAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql)
    { await using var cmd = new NpgsqlCommand(sql, c, t); await cmd.ExecuteNonQueryAsync(); }
}
