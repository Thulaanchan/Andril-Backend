using System.Security.Cryptography;
using Andril.Persistence.Configurations;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Deployment;
using Andril.Persistence.Repositories.Communication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamBRestrictedRolePostgresTests
{
    [LocalPostgresFact]
    public async Task CanonicalEntitlements_FailedInstallRollsBackAndPartialStateBlocksRetry()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        foreach (var track in DatabaseDeploymentPlan.OrderedTracks.Take(5))
        {
            await using var connection = new NpgsqlConnection(fixture.OwnerConnection);
            await using var db = track.CreateDbContext(connection);
            await db.Database.MigrateAsync();
        }
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
            "install-canonical-entitlements.sql"));
        var failedSql = sql.Replace("COMMIT;", "SELECT 1 / 0; COMMIT;", StringComparison.Ordinal);
        var failed = await Assert.ThrowsAsync<PostgresException>(() =>
            DatabaseDeploymentPlan.DeployAllAsync(fixture.OwnerConnection, failedSql));
        Assert.Equal(PostgresErrorCodes.DivisionByZero, failed.SqlState);
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT to_regclass('andril_economy.premium_entitlement_transitions') IS NOT NULL"));
        await fixture.ExecOwnerAsync("CREATE TABLE andril_economy.premium_entitlement_transitions (fake integer)");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DatabaseDeploymentPlan.DeployAllAsync(fixture.OwnerConnection, sql));
        await fixture.ExecOwnerAsync("DROP TABLE andril_economy.premium_entitlement_transitions");
        var recovered = await DatabaseDeploymentPlan.DeployAllAsync(fixture.OwnerConnection, sql);
        Assert.Equal(20, recovered.MigratedTracks);
        Assert.True(recovered.CanonicalEntitlementsInstalled);
    }

    // MIG-B05-SEC-01 / SEC-13: real PostgreSQL, non-superuser migration owner.
    // These are acceptance regressions, not a workaround for the known RLS defect.
    [LocalPostgresFact]
    public async Task Messaging_MIG_B05_FreshRestrictedOwnerDeployment()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        await AssertMessagingMigrationOwnerAsync(fixture);
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
            "install-canonical-entitlements.sql"));
        var result = await DatabaseDeploymentPlan.DeployAllAsync(fixture.OwnerConnection, sql);
        Assert.Equal(DatabaseDeploymentPlan.OrderedTracks.Count, result.MigratedTracks);
        Assert.True(result.CanonicalEntitlementsInstalled);
        foreach (var track in DatabaseDeploymentPlan.OrderedTracks)
        {
            await using var connection = new NpgsqlConnection(fixture.OwnerConnection);
            await using var db = track.CreateDbContext(connection);
            Assert.Equal(db.Database.GetMigrations().Order(StringComparer.Ordinal),
                (await db.Database.GetAppliedMigrationsAsync()).Order(StringComparer.Ordinal));
        }
        var repeated = await DatabaseDeploymentPlan.DeployAllAsync(fixture.OwnerConnection, sql);
        Assert.Equal(DatabaseDeploymentPlan.OrderedTracks.Count, repeated.MigratedTracks);
        Assert.True(repeated.CanonicalEntitlementsInstalled);
        foreach (var track in DatabaseDeploymentPlan.OrderedTracks)
        {
            await using var connection = new NpgsqlConnection(fixture.OwnerConnection);
            await using var db = track.CreateDbContext(connection);
            Assert.Equal(db.Database.GetMigrations().Order(StringComparer.Ordinal),
                (await db.Database.GetAppliedMigrationsAsync()).Order(StringComparer.Ordinal));
        }
        await AssertMessagingPolicyPlanningAsync(fixture);
    }

    // MIG-B05-SEC-14: upgrade from the existing initial Messaging migration.
    // This fixture is disposable; the actual preserved rehearsal is never modified.
    [LocalPostgresFact]
    public async Task Messaging_MIG_B05_UpgradeFromInitialRestrictedOwner()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        await AssertMessagingMigrationOwnerAsync(fixture);
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
            "install-canonical-entitlements.sql"));
        const string initial = "20261202050000_InitialMessagingStore";
        var messaging = DatabaseDeploymentPlan.OrderedTracks.Single(t => t.ContextType == typeof(MessagingStoreDbContext));
        foreach (var track in DatabaseDeploymentPlan.OrderedTracks.Where(t => t.Order < messaging.Order))
        {
            if (track.ContextType == typeof(GroupsDbContext))
                await fixture.ExecOwnerAsync(sql);
            await using var connection = new NpgsqlConnection(fixture.OwnerConnection);
            await using var prerequisite = track.CreateDbContext(connection);
            await prerequisite.Database.MigrateAsync();
        }

        await using var chatConnection = new NpgsqlConnection(fixture.OwnerConnection);
        await using var chat = messaging.CreateDbContext(chatConnection);
        await chat.GetService<IMigrator>().MigrateAsync(initial);
        Assert.Equal(new[] { initial }, (await chat.Database.GetAppliedMigrationsAsync()).ToArray());
        await chat.Database.MigrateAsync();
        Assert.Equal(chat.Database.GetMigrations().Order(StringComparer.Ordinal),
            (await chat.Database.GetAppliedMigrationsAsync()).Order(StringComparer.Ordinal));
        await AssertMessagingPolicyPlanningAsync(fixture);

        // Forward correction must roll back before the published migration
        // removes is_active, then reapply without restoring recursive RLS.
        await chat.GetService<IMigrator>().MigrateAsync(initial);
        Assert.Equal(new[] { initial }, (await chat.Database.GetAppliedMigrationsAsync()).ToArray());
        await AssertMessagingInitialPolicyPlanningAsync(fixture);

        // Force a failure after the published migration's first ALTER TABLEs.
        // Its DDL/history must roll back atomically; the prerequisite is a
        // separately committed migration and may remain applied.
        await fixture.ExecOwnerAsync("CREATE TABLE andril_chat.message_receipts (test_collision integer)");
        var failed = await Assert.ThrowsAsync<PostgresException>(() => chat.Database.MigrateAsync());
        Assert.Equal(PostgresErrorCodes.DuplicateTable, failed.SqlState);
        Assert.DoesNotContain("20261203020000_MessagingGroupChatAndReceipts",
            await chat.Database.GetAppliedMigrationsAsync());
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection, """
            SELECT EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema = 'andril_chat' AND table_name = 'conversations'
                  AND column_name = 'conversation_kind')
            """));
        await fixture.ExecOwnerAsync("DROP TABLE andril_chat.message_receipts");
        await chat.Database.MigrateAsync();
        Assert.Equal(chat.Database.GetMigrations().Order(StringComparer.Ordinal),
            (await chat.Database.GetAppliedMigrationsAsync()).Order(StringComparer.Ordinal));
        await AssertMessagingPolicyPlanningAsync(fixture);
    }

    private static async Task AssertMessagingMigrationOwnerAsync(RestrictedFixture fixture)
    {
        Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection, """
            SELECT NOT rolsuper AND NOT rolbypassrls AND NOT rolcreatedb
                AND NOT rolcreaterole AND NOT rolreplication AND NOT rolinherit
            FROM pg_catalog.pg_roles WHERE rolname = current_user
            """));
    }

    private static async Task AssertMessagingPolicyPlanningAsync(RestrictedFixture fixture)
    {
        Assert.Equal(6L, await fixture.ScalarAsync<long>(fixture.OwnerConnection, """
            SELECT count(*) FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'andril_chat' AND c.relkind IN ('r','p')
              AND c.relname IN ('conversations','conversation_participants','messages',
                                'message_receipts','call_sessions','call_webhook_events')
              AND c.relrowsecurity AND c.relforcerowsecurity
            """));
        // EXPLAIN without ANALYZE tests policy expansion without returning private row data.
        // An explicit insufficient-privilege denial is acceptable for a context-free owner.
        // Recursive expansion (42P17), or any other unexpected SQL failure, is not acceptable.
        foreach (var table in new[] { "conversations", "conversation_participants", "messages", "message_receipts" })
        {
            try
            {
                await fixture.ExecOwnerAsync($"EXPLAIN SELECT 1 FROM andril_chat.{table}");
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                // Context-free owner access denied; no recursion failure is suppressed.
            }
        }

        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            $"SELECT has_table_privilege('{fixture.RuntimeRole}', 'andril_chat.conversation_participants', 'SELECT')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            $"SELECT has_function_privilege('{fixture.RuntimeRole}', 'andril_chat.append_message(uuid,uuid,text,uuid,uuid,text,text,timestamp with time zone)', 'EXECUTE')"));

        // A runtime login cannot turn a fabricated subject/profile into access.
        // Grant only schema lookup so the function privilege is tested directly.
        await fixture.ExecOwnerAsync($"GRANT USAGE ON SCHEMA andril_chat TO \"{fixture.RuntimeRole}\"");
        await using var runtime = new NpgsqlConnection(fixture.RuntimeConnection);
        await runtime.OpenAsync();
        await using (var forged = new NpgsqlCommand("""
            SELECT andril_chat.participant_authorized(
                '11111111-1111-1111-1111-111111111111'::uuid,
                'social', '22222222-2222-2222-2222-222222222222'::uuid)
            """, runtime))
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(() => forged.ExecuteScalarAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
        await using (var direct = new NpgsqlCommand(
            "SELECT count(*) FROM andril_chat.conversation_participants", runtime))
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(() => direct.ExecuteScalarAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
    }

    private static async Task AssertMessagingInitialPolicyPlanningAsync(RestrictedFixture fixture)
    {
        foreach (var table in new[] { "conversations", "conversation_participants", "messages" })
            await fixture.ExecOwnerAsync($"EXPLAIN SELECT 1 FROM andril_chat.{table}");
    }

    [LocalPostgresFact]
    public async Task Messaging_MIG_B06_RestrictedOperationGrantsDenyForgedAndPooledCallers()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        var entitlementSql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
            "install-canonical-entitlements.sql"));
        await DatabaseDeploymentPlan.DeployAllAsync(fixture.OwnerConnection, entitlementSql);

        var subjectA = Guid.NewGuid();
        var subjectB = Guid.NewGuid();
        var subjectC = Guid.NewGuid();
        var accountA = Guid.NewGuid();
        var accountB = Guid.NewGuid();
        var accountC = Guid.NewGuid();
        var profileA = Guid.NewGuid();
        var profileB = Guid.NewGuid();
        var profileC = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_identity.accounts(id,supabase_user_id,created_at_utc,updated_at_utc)
            VALUES ('{accountA}','{subjectA}','{now:O}','{now:O}'),
                   ('{accountB}','{subjectB}','{now:O}','{now:O}'),
                   ('{accountC}','{subjectC}','{now:O}','{now:O}');
            INSERT INTO andril_identity.private_module_profiles(id,account_id,module,created_at_utc)
            VALUES ('{profileA}','{accountA}','social','{now:O}'),
                   ('{profileB}','{accountB}','social','{now:O}'),
                   ('{profileC}','{accountC}','social','{now:O}');
            INSERT INTO andril_identity.account_starter_memberships(account_id,module,activated_at_utc,social_opt_in_at_utc)
            VALUES ('{accountA}','social','{now:O}','{now:O}'),
                   ('{accountB}','social','{now:O}','{now:O}'),
                   ('{accountC}','social','{now:O}','{now:O}');
            GRANT USAGE ON SCHEMA andril_chat TO "{fixture.RuntimeRole}", "{fixture.IssuerRole}";
            GRANT EXECUTE ON FUNCTION
                andril_chat.create_or_get_conversation(uuid,text,uuid,uuid,uuid),
                andril_chat.list_conversations(uuid,varchar,uuid,integer),
                andril_chat.append_message(uuid,uuid,text,uuid,uuid,text,text,timestamptz),
                andril_chat.read_messages(uuid,text,uuid,uuid,integer),
                andril_chat.record_message_receipt(uuid,varchar,uuid,uuid,uuid,varchar,timestamptz),
                andril_chat.create_call_session(uuid,varchar,uuid,varchar,varchar,uuid,uuid,uuid,timestamptz),
                andril_chat.transition_call_session(uuid,bigint,varchar,timestamptz),
                andril_chat.create_or_sync_group_conversation(uuid,varchar,uuid,uuid,uuid)
                TO "{fixture.RuntimeRole}";
            GRANT EXECUTE ON FUNCTION andril_chat.issue_operation_grant(
                text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint)
                TO "{fixture.IssuerRole}";
            """);

        // The maintenance login in CI is not a superuser and cannot connect to
        // this database after PUBLIC revocation. Seed the FORCE RLS lifecycle
        // table as its actual owner, with an exact fixture-only INSERT policy.
        // Policy creation, seed and removal are atomic: no other transaction
        // sees this policy, and no runtime or issuer role receives new rights.
        await fixture.ExecOwnerAsync($"""
            BEGIN;
            CREATE POLICY fixture_lifecycle_seed ON andril_identity.account_module_lifecycles
                FOR INSERT TO CURRENT_USER WITH CHECK (
                    module = 'social' AND account_id IN ('{accountA}','{accountB}','{accountC}')
                    AND state = 'active' AND revision = 1);
            INSERT INTO andril_identity.account_module_lifecycles(account_id,module,state,revision)
            VALUES ('{accountA}','social','active',1),
                   ('{accountB}','social','active',1),
                   ('{accountC}','social','active',1);
            DROP POLICY fixture_lifecycle_seed ON andril_identity.account_module_lifecycles;
            COMMIT;
            """);

        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            $"SELECT has_function_privilege('{fixture.RuntimeRole}', 'andril_chat.issue_operation_grant(text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint)', 'EXECUTE')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            $"SELECT has_function_privilege('{fixture.AccountsRole}', 'andril_chat.issue_operation_grant(text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint)', 'EXECUTE')"));
        Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            $"SELECT has_function_privilege('{fixture.IssuerRole}', 'andril_chat.issue_operation_grant(text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint)', 'EXECUTE')"));
        await using (var accounts = new NpgsqlConnection(fixture.AccountsConnection))
        {
            await accounts.OpenAsync();
            var deniedIssue = await Assert.ThrowsAsync<PostgresException>(() => ScalarQueryAsync<Guid>(accounts,
                $"SELECT andril_chat.issue_operation_grant('list','{subjectA}','{accountA}','social','{profileA}',NULL,NULL,NULL,NULL,NULL,1,1)"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, deniedIssue.SqlState);
        }
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            $"SELECT has_table_privilege('{fixture.IssuerRole}', 'andril_chat.operation_grants', 'INSERT')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            $"SELECT has_function_privilege('{fixture.RuntimeRole}', 'andril_groups.create_group(uuid,text,integer,uuid,text,text,text,boolean)', 'EXECUTE')"));

        var pooledRuntime = new NpgsqlConnectionStringBuilder(fixture.RuntimeConnection)
        {
            Pooling = true,
            MaxPoolSize = 1
        };
        await using var runtime = new NpgsqlConnection(pooledRuntime.ConnectionString);
        await runtime.OpenAsync();
        var directDenied = await Assert.ThrowsAsync<PostgresException>(() =>
            ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_chat.conversation_participants"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, directDenied.SqlState);

        // Caller-controlled GUCs and supplied IDs do not create authority.
        await using (var forged = await runtime.BeginTransactionAsync())
        {
            await SetMessagingScopeAsync(runtime, forged, Guid.NewGuid(), subjectA, accountA, "social", profileA);
            Assert.False(await ScalarQueryAsync<bool>(runtime,
                $"SELECT andril_chat.create_or_get_conversation('{subjectA}','social','{conversation}','{profileA}','{profileB}')", forged));
            await forged.RollbackAsync();
        }

        Guid committedGrant;
        int committedBackendPid;
        await using (var authorized = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, authorized, accountA,
                new("create_direct", subjectA, "social", profileA, conversation, profileB));
            committedGrant = grant;
            committedBackendPid = await ScalarQueryAsync<int>(runtime, "SELECT pg_backend_pid()", authorized);
            await SetMessagingScopeAsync(runtime, authorized, grant, subjectA, accountA, "social", profileA);
            Assert.True(await ScalarQueryAsync<bool>(runtime,
                $"SELECT andril_chat.create_or_get_conversation('{subjectA}','social','{conversation}','{profileA}','{profileB}')", authorized));
            await authorized.CommitAsync();
        }
        // Force a real pooled checkout of the same backend, then try replay.
        await runtime.CloseAsync();
        await runtime.OpenAsync();
        Assert.Equal(committedBackendPid, await ScalarQueryAsync<int>(runtime, "SELECT pg_backend_pid()"));
        await using (var replay = await runtime.BeginTransactionAsync())
        {
            await SetMessagingScopeAsync(runtime, replay, committedGrant, subjectA, accountA, "social", profileA);
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime,
                $"SELECT count(*) FROM andril_chat.list_conversations('{subjectA}','social','{profileA}',10)", replay));
            await replay.RollbackAsync();
        }

        await using (var member = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, member, accountA,
                new("list", subjectA, "social", profileA, null));
            await SetMessagingScopeAsync(runtime, member, grant, subjectA, accountA, "social", profileA);
            Assert.Equal(conversation, await ScalarQueryAsync<Guid>(runtime,
                $"SELECT conversation_id FROM andril_chat.list_conversations('{subjectA}','social','{profileA}',10)", member));

            await ExecAsync(runtime, $"SELECT set_config('andril.profile','{profileB}',true)", member);
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime,
                $"SELECT count(*) FROM andril_chat.list_conversations('{subjectA}','social','{profileB}',10)", member));
            await ExecAsync(runtime, $"SELECT set_config('andril.profile','{profileA}',true)", member);
            await ExecAsync(runtime, $"SELECT set_config('andril.account','{accountB}',true)", member);
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime,
                $"SELECT count(*) FROM andril_chat.list_conversations('{subjectA}','social','{profileA}',10)", member));
            await ExecAsync(runtime, $"SELECT set_config('andril.account','{accountA}',true)", member);

            await ExecAsync(runtime, $"SELECT set_config('andril.subject','{subjectB}',true)", member);
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime,
                $"SELECT count(*) FROM andril_chat.list_conversations('{subjectB}','social','{profileB}',10)", member));
            await ExecAsync(runtime, "SELECT set_config('andril.subject','',true), set_config('andril.module','hobbies',true)", member);
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime,
                $"SELECT count(*) FROM andril_chat.list_conversations('{subjectA}','hobbies','{profileA}',10)", member));
            await member.RollbackAsync();
        }

        await using (var outsider = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, outsider, accountC,
                new("list", subjectC, "social", profileC, null));
            await SetMessagingScopeAsync(runtime, outsider, grant, subjectC, accountC, "social", profileC);
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime,
                $"SELECT count(*) FROM andril_chat.list_conversations('{subjectC}','social','{profileC}',10)", outsider));
            await outsider.RollbackAsync();
        }

        var message = Guid.NewGuid();
        await using (var append = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, append, accountA,
                new("append", subjectA, "social", profileA, conversation, message));
            await SetMessagingScopeAsync(runtime, append, grant, subjectA, accountA, "social", profileA);
            Assert.True(await ScalarQueryAsync<bool>(runtime,
                $"SELECT andril_chat.append_message('{subjectA}','{message}','social','{conversation}','{profileA}','hello',NULL,'{now:O}')", append));
            await append.CommitAsync();
        }
        await using (var receipt = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, receipt, accountB,
                new("receipt", subjectB, "social", profileB, conversation, message));
            await SetMessagingScopeAsync(runtime, receipt, grant, subjectB, accountB, "social", profileB);
            Assert.True(await ScalarQueryAsync<bool>(runtime,
                $"SELECT andril_chat.record_message_receipt('{subjectB}','social','{conversation}','{profileB}','{message}','read','{now:O}')", receipt));
            Assert.False(await ScalarQueryAsync<bool>(runtime,
                $"SELECT andril_chat.record_message_receipt('{subjectC}','social','{conversation}','{profileC}','{message}','read','{now:O}')", receipt));
            await receipt.CommitAsync();
        }

        var call = Guid.NewGuid();
        await using (var createCall = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, createCall, accountA,
                new("create_call", subjectA, "social", profileA, conversation, call));
            await SetMessagingScopeAsync(runtime, createCall, grant, subjectA, accountA, "social", profileA);
            Assert.True(await ScalarQueryAsync<bool>(runtime,
                $"SELECT andril_chat.create_call_session('{call}','social','{conversation}','audio','room','{subjectA}','{profileA}','{profileB}','{now:O}')", createCall));
            await createCall.CommitAsync();
        }
        await using (var ring = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, ring, accountA,
                new("transition_call", subjectA, "social", profileA, conversation, call, "ringing"));
            await SetMessagingScopeAsync(runtime, ring, grant, subjectA, accountA, "social", profileA);
            Assert.True(await ScalarQueryAsync<bool>(runtime,
                $"SELECT andril_chat.transition_call_session('{call}',1,'ringing','{now:O}')", ring));
            await ring.CommitAsync();
        }
        await using (var wrongCaller = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, wrongCaller, accountA,
                new("transition_call", subjectA, "social", profileA, conversation, call, "accepted"));
            await SetMessagingScopeAsync(runtime, wrongCaller, grant, subjectA, accountA, "social", profileA);
            var deniedTransition = await Assert.ThrowsAsync<PostgresException>(() =>
                ScalarQueryAsync<bool>(runtime,
                    $"SELECT andril_chat.transition_call_session('{call}',2,'accepted','{now:O}')", wrongCaller));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, deniedTransition.SqlState);
            await wrongCaller.RollbackAsync();
        }
        await using (var callee = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, callee, accountB,
                new("transition_call", subjectB, "social", profileB, conversation, call, "accepted"));
            await SetMessagingScopeAsync(runtime, callee, grant, subjectB, accountB, "social", profileB);
            Assert.True(await ScalarQueryAsync<bool>(runtime,
                $"SELECT andril_chat.transition_call_session('{call}',2,'accepted','{now:O}')", callee));
            await callee.CommitAsync();
        }

        var group = Guid.NewGuid();
        var groupConversation = Guid.NewGuid();
        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_groups.groups(id,module,kind,name,creator_profile_id,visibility,
                is_discoverable,is_active,is_open,revision)
            VALUES ('{group}','social',3,'Fixture group','{profileA}','private',false,true,true,1);
            INSERT INTO andril_groups.memberships(group_id,module,profile_id,joined_at_utc)
            VALUES ('{group}','social','{profileA}','{now:O}'),
                   ('{group}','social','{profileB}','{now:O}');
            """);
        await using (var sync = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, sync, accountA,
                new("sync_group", subjectA, "social", profileA,
                    groupConversation, group, GroupId: group));
            await SetMessagingScopeAsync(runtime, sync, grant, subjectA, accountA, "social", profileA);
            Assert.Equal(groupConversation, await ScalarQueryAsync<Guid>(runtime,
                $"SELECT andril_chat.create_or_sync_group_conversation('{subjectA}','social','{groupConversation}','{group}','{profileA}')", sync));
            await sync.CommitAsync();
        }
        await using (var groupOutsider = await runtime.BeginTransactionAsync())
        {
            var outsiderConversation = Guid.NewGuid();
            var grant = await IssueMessagingGrantAsync(fixture, runtime, groupOutsider, accountC,
                new("sync_group", subjectC, "social", profileC,
                    outsiderConversation, group, GroupId: group));
            await SetMessagingScopeAsync(runtime, groupOutsider, grant, subjectC, accountC, "social", profileC);
            Assert.True(await ScalarQueryAsync<bool>(runtime,
                $"SELECT andril_chat.create_or_sync_group_conversation('{subjectC}','social','{outsiderConversation}','{group}','{profileC}') IS NULL", groupOutsider));
            await groupOutsider.RollbackAsync();
        }
        await fixture.ExecOwnerAsync($"UPDATE andril_groups.memberships SET departed_at_utc = '{now.AddSeconds(1):O}' WHERE group_id = '{group}' AND profile_id = '{profileB}'");
        await using (var departed = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, departed, accountB,
                new("list", subjectB, "social", profileB, null));
            await SetMessagingScopeAsync(runtime, departed, grant, subjectB, accountB, "social", profileB);
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime,
                $"SELECT count(*) FROM andril_chat.list_conversations('{subjectB}','social','{profileB}',20) WHERE conversation_id = '{groupConversation}'", departed));
            await departed.RollbackAsync();
        }

        // Expiry is evaluated at use time, even inside the same transaction.
        await using (var expired = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, expired, accountA,
                new("list", subjectA, "social", profileA, null));
            await SetMessagingScopeAsync(runtime, expired, grant, subjectA, accountA, "social", profileA);
            // The owner owns the grant table; neither runtime nor issuer gets
            // direct UPDATE. Verify that the exact issued grant was expired.
            Assert.Equal(1L, await fixture.ScalarAsync<long>(fixture.OwnerConnection, $"""
                WITH changed AS (
                    UPDATE andril_chat.operation_grants
                    SET expires_at = clock_timestamp() - interval '1 second'
                    WHERE token = '{grant}' RETURNING 1
                ) SELECT count(*) FROM changed
                """));
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime,
                $"SELECT count(*) FROM andril_chat.list_conversations('{subjectA}','social','{profileA}',10)", expired));
            await expired.RollbackAsync();
        }

        // Revocation is checked on each use even for a freshly issued grant.
        // Simulate external revocation in this disposable fixture without
        // BYPASSRLS or a persistent policy. The owner-only policies are scoped
        // to exactly one participant and removed before the transaction commits.
        await fixture.ExecOwnerAsync($"""
            BEGIN;
            SET LOCAL lock_timeout = '5s';
            CREATE POLICY fixture_participant_revoke_read ON andril_chat.conversation_participants
                FOR SELECT TO CURRENT_USER USING (
                    module = 'social' AND conversation_id = '{conversation}'
                    AND module_profile_id = '{profileA}');
            CREATE POLICY fixture_participant_revoke_write ON andril_chat.conversation_participants
                FOR UPDATE TO CURRENT_USER USING (
                    module = 'social' AND conversation_id = '{conversation}'
                    AND module_profile_id = '{profileA}' AND is_active)
                WITH CHECK (
                    module = 'social' AND conversation_id = '{conversation}'
                    AND module_profile_id = '{profileA}' AND NOT is_active);
            DO $fixture$
            DECLARE affected bigint;
            BEGIN
                UPDATE andril_chat.conversation_participants SET is_active = false
                WHERE module = 'social' AND conversation_id = '{conversation}'
                  AND module_profile_id = '{profileA}' AND is_active;
                GET DIAGNOSTICS affected = ROW_COUNT;
                IF affected <> 1 THEN
                    RAISE EXCEPTION 'Expected exactly one participant revocation';
                END IF;
            END;
            $fixture$;
            DROP POLICY fixture_participant_revoke_write ON andril_chat.conversation_participants;
            DROP POLICY fixture_participant_revoke_read ON andril_chat.conversation_participants;
            COMMIT;
            """);
        await using (var revoked = await runtime.BeginTransactionAsync())
        {
            var grant = await IssueMessagingGrantAsync(fixture, runtime, revoked, accountA,
                new("list", subjectA, "social", profileA, null));
            await SetMessagingScopeAsync(runtime, revoked, grant, subjectA, accountA, "social", profileA);
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime,
                $"SELECT count(*) FROM andril_chat.list_conversations('{subjectA}','social','{profileA}',10) WHERE conversation_id = '{conversation}'", revoked));
            await revoked.RollbackAsync();
        }
    }

    private static async Task<Guid> IssueMessagingGrantAsync(RestrictedFixture fixture,
        NpgsqlConnection runtime, NpgsqlTransaction transaction, Guid accountId, ChatOperationGrantScope scope)
    {
        await using var backend = new NpgsqlCommand(
            "SELECT pg_backend_pid(), txid_current()", runtime, transaction);
        int pid;
        long txid;
        await using (var reader = await backend.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            pid = reader.GetInt32(0);
            txid = reader.GetInt64(1);
        }
        await using var issuer = new NpgsqlConnection(fixture.IssuerConnection);
        await issuer.OpenAsync();
        await using var issue = new NpgsqlCommand("""
            SELECT andril_chat.issue_operation_grant(@op,@subject,@account,@module,@profile,
                @conversation,@resource,@resource_text,@resource_aux,@group_id,@pid,@txid)
            """, issuer);
        static void Add(NpgsqlCommand cmd, string name, NpgsqlDbType type, object? value) =>
            cmd.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
        Add(issue, "op", NpgsqlDbType.Text, scope.Operation);
        Add(issue, "subject", NpgsqlDbType.Uuid, scope.SubjectId);
        Add(issue, "account", NpgsqlDbType.Uuid, accountId);
        Add(issue, "module", NpgsqlDbType.Text, scope.Module);
        Add(issue, "profile", NpgsqlDbType.Uuid, scope.ActorProfileId);
        Add(issue, "conversation", NpgsqlDbType.Uuid, scope.ConversationId);
        Add(issue, "resource", NpgsqlDbType.Uuid, scope.ResourceId);
        Add(issue, "resource_text", NpgsqlDbType.Text, scope.ResourceText);
        Add(issue, "resource_aux", NpgsqlDbType.Text, scope.ResourceAux);
        Add(issue, "group_id", NpgsqlDbType.Uuid, scope.GroupId);
        Add(issue, "pid", NpgsqlDbType.Integer, pid);
        Add(issue, "txid", NpgsqlDbType.Bigint, txid);
        return Assert.IsType<Guid>(await issue.ExecuteScalarAsync());
    }

    private static Task SetMessagingScopeAsync(NpgsqlConnection runtime, NpgsqlTransaction transaction,
        Guid grant, Guid subject, Guid account, string module, Guid profile) =>
        ExecAsync(runtime, $"SELECT set_config('andril.chat_grant','{grant}',true), set_config('andril.subject','{subject}',true), set_config('andril.account','{account}',true), set_config('andril.module','{module}',true), set_config('andril.profile','{profile}',true)", transaction);

    [LocalPostgresFact]
    public async Task HobbiesGallery_RestrictedRole_IsFencedToSessionProfileAndPublicDenied()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        await using (var gallery = fixture.OpenGallery(fixture.OwnerConnection))
            await gallery.Database.MigrateAsync();

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var mediaA = Guid.NewGuid();
        var mediaB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_hobbies."GalleryMedia"
            ("Id","OwnerModuleProfileId","Module","Title","Category","MediaType","StorageObjectKey","IsPrivate","IsDeleted","CreatedAtUtc")
            VALUES
            ('{mediaA}', '{ownerA}', 'Hobbies', 'Owner A Photo', 'Nature', 'image/jpeg', 'obj-a', true, false, '{now:O}'),
            ('{mediaB}', '{ownerB}', 'Hobbies', 'Owner B Photo', 'Nature', 'image/jpeg', 'obj-b', true, false, '{now:O}');
            INSERT INTO andril_hobbies."GalleryPreferences" ("OwnerModuleProfileId", "CoverMediaId")
            VALUES ('{ownerA}', '{mediaA}'), ('{ownerB}', '{mediaB}');
            """);

        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_schema_privilege('public', 'andril_hobbies', 'USAGE')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_hobbies.\"GalleryMedia\"', 'SELECT')"));

        await fixture.ExecOwnerAsync($"""
            GRANT USAGE ON SCHEMA andril_hobbies TO "{fixture.RuntimeRole}";
            GRANT SELECT, INSERT, UPDATE, DELETE ON andril_hobbies."GalleryMedia",
                andril_hobbies."GalleryPreferences",
                andril_hobbies."GalleryUploadOperations" TO "{fixture.RuntimeRole}";
            """);

        await using var runtime = new NpgsqlConnection(fixture.RuntimeConnection);
        await runtime.OpenAsync();

        // Missing session profile -> 0 rows visible, insert denied by RLS.
        Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_hobbies.\"GalleryMedia\""));
        var deniedInsert = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(runtime, $"""
            INSERT INTO andril_hobbies."GalleryMedia"
            ("Id","OwnerModuleProfileId","Module","Title","Category","MediaType","StorageObjectKey","IsPrivate","IsDeleted","CreatedAtUtc")
            VALUES ('{Guid.NewGuid()}', '{ownerB}', 'Hobbies', 'Spoofed', 'Nature', 'image/jpeg', 'obj-spoof', true, false, '{now:O}')
            """));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, deniedInsert.SqlState);

        // Bound to ownerA -> sees ONLY ownerA, foreign update/insert fail closed.
        await using var tx = await runtime.BeginTransactionAsync();
        await ExecAsync(runtime, $"SELECT set_config('andril.hobbies_profile', '{ownerA}', true)", tx);
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_hobbies.\"GalleryMedia\"", tx));
        Assert.Equal(ownerA, await ScalarQueryAsync<Guid>(runtime, "SELECT \"OwnerModuleProfileId\" FROM andril_hobbies.\"GalleryMedia\"", tx));
        Assert.Equal(0, await ExecCountAsync(runtime, $"UPDATE andril_hobbies.\"GalleryMedia\" SET \"Title\"='Tamper' WHERE \"OwnerModuleProfileId\"='{ownerB}'", tx));
        await tx.CommitAsync();
    }

    [LocalPostgresFact]
    public async Task HobbiesMapAndFlightPoints_RestrictedRole_IsFencedAndLedgerImmutableAndCrossOwnerReversalDenied()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        await using (var map = fixture.OpenMap(fixture.OwnerConnection))
            await map.Database.MigrateAsync();

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var attraction = Guid.NewGuid();
        var contribA = Guid.NewGuid();
        var sessionA = Guid.NewGuid();
        var grantA = Guid.NewGuid();
        var grantB = Guid.NewGuid();
        var contribB = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        const string emptyEvidence = "{}";
        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_hobbies.map_attractions (attraction_id, name, latitude, longitude)
            VALUES ('{attraction}', 'Harbour Overlook', 6.9271, 79.8612);
            INSERT INTO andril_hobbies.map_contribution_capture_sessions
            (session_id, owner_hobbies_module_profile_id, attraction_id, started_at_utc)
            VALUES ('{sessionA}', '{ownerA}', '{attraction}', '{now:O}'), ('{sessionB}', '{ownerB}', '{attraction}', '{now:O}');
            INSERT INTO andril_hobbies.map_contributions
            (contribution_id, owner_hobbies_module_profile_id, attraction_id, capture_session_id, private_photo_storage_object_key, description, location_evidence, submitted_at_utc, moderation_status)
            VALUES
            ('{contribA}', '{ownerA}', '{attraction}', '{sessionA}', 'k-a', 'desc a', '{emptyEvidence}'::jsonb, '{now:O}', 1),
            ('{contribB}', '{ownerB}', '{attraction}', '{sessionB}', 'k-b', 'desc b', '{emptyEvidence}'::jsonb, '{now:O}', 1);
            INSERT INTO andril_hobbies.flight_point_ledger
            (ledger_entry_id, owner_hobbies_module_profile_id, contribution_id, attraction_id, entry_type, reward_type, points_delta, idempotency_key, reversed_entry_id, created_at_utc)
            VALUES
            ('{grantA}', '{ownerA}', '{contribA}', '{attraction}', 1, 1, 5, 'key-a', NULL, '{now:O}'),
            ('{grantB}', '{ownerB}', '{contribB}', '{attraction}', 1, 1, 5, 'key-b', NULL, '{now:O}');
            """);

        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_hobbies.flight_point_ledger', 'SELECT')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_hobbies.map_private_media', 'SELECT')"));

        await fixture.ExecOwnerAsync($"""
            GRANT USAGE ON SCHEMA andril_hobbies TO "{fixture.RuntimeRole}";
            GRANT SELECT, INSERT, UPDATE, DELETE ON andril_hobbies.flight_point_ledger,
                andril_hobbies.map_contributions,
                andril_hobbies.map_contribution_capture_sessions,
                andril_hobbies.map_private_media,
                andril_hobbies.map_moderation_receipts,
                andril_hobbies.map_attractions TO "{fixture.RuntimeRole}";
            """);

        await using var runtime = new NpgsqlConnection(fixture.RuntimeConnection);
        await runtime.OpenAsync();
        await using var tx = await runtime.BeginTransactionAsync();
        await ExecAsync(runtime, $"SELECT set_config('andril.hobbies_profile', '{ownerA}', true)", tx);

        // Restricted role sees only ownerA's ledger & contributions (never ownerB), and can still read public attractions.
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_hobbies.flight_point_ledger", tx));
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_hobbies.map_contributions", tx));
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_hobbies.map_attractions", tx));

        // Even with SQL DML grants, RLS blocks ledger DELETE and cross-owner reversal INSERT.
        Assert.Equal(0, await ExecCountAsync(runtime, $"DELETE FROM andril_hobbies.flight_point_ledger WHERE ledger_entry_id = '{grantA}'", tx));
        var deniedCrossReversal = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(runtime, $"""
            INSERT INTO andril_hobbies.flight_point_ledger
            (ledger_entry_id, owner_hobbies_module_profile_id, contribution_id, attraction_id, entry_type, reward_type, points_delta, idempotency_key, reversed_entry_id, created_at_utc)
            VALUES ('{Guid.NewGuid()}', '{ownerA}', '{contribA}', '{attraction}', 2, 1, -5, 'rev-cross', '{grantB}', '{now:O}')
            """, tx));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, deniedCrossReversal.SqlState);
        await tx.RollbackAsync();
    }

    [LocalPostgresFact]
    public async Task Accounts_RestrictedRole_EnforcesPublicRevocationSessionScopeAndDeniesAdminTables()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        await using (var accounts = fixture.OpenAccounts(fixture.OwnerConnection))
            await accounts.Database.MigrateAsync();

        var subjectA = Guid.NewGuid();
        var subjectB = Guid.NewGuid();
        var accountA = Guid.NewGuid();
        var accountB = Guid.NewGuid();
        var profileAHobbies = Guid.NewGuid();
        var profileALearning = Guid.NewGuid();
        var profileBHobbies = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_identity.accounts (id, supabase_user_id, created_at_utc, updated_at_utc)
            VALUES ('{accountA}', '{subjectA}', '{now:O}', '{now:O}'), ('{accountB}', '{subjectB}', '{now:O}', '{now:O}');
            INSERT INTO andril_identity.private_module_profiles (id, account_id, module, created_at_utc, display_name, visibility)
            VALUES
            ('{profileAHobbies}', '{accountA}', 'hobbies', '{now:O}', 'Alpha Hobbies', 'private'),
            ('{profileALearning}', '{accountA}', 'learning', '{now:O}', 'Alpha Learning', 'private'),
            ('{profileBHobbies}', '{accountB}', 'hobbies', '{now:O}', 'Beta Hobbies', 'private');
            INSERT INTO andril_identity.account_privacy_settings
            (account_id, profile_discoverability, ghost_mode_enabled, direct_messaging_policy, allow_friend_requests, show_active_module, created_at_utc, updated_at_utc)
            VALUES ('{accountA}', 'private', true, 'disabled', false, false, '{now:O}', '{now:O}'),
                   ('{accountB}', 'private', true, 'disabled', false, false, '{now:O}', '{now:O}');
            INSERT INTO andril_identity.account_language_preferences
            (account_id, language, created_at_utc, updated_at_utc)
            VALUES ('{accountA}', 'en', '{now:O}', '{now:O}'), ('{accountB}', 'ta', '{now:O}', '{now:O}');
            INSERT INTO andril_identity.account_profile_locations
            (profile_id, account_id, module, city, region, created_at_utc, updated_at_utc)
            VALUES
            ('{profileAHobbies}', '{accountA}', 'hobbies', 'Colombo', 'Western', '{now:O}', '{now:O}'),
            ('{profileALearning}', '{accountA}', 'learning', 'Kandy', 'Central', '{now:O}', '{now:O}'),
            ('{profileBHobbies}', '{accountB}', 'hobbies', 'Galle', 'Southern', '{now:O}', '{now:O}');
            INSERT INTO andril_identity.profile_additional_photos
            (id, profile_id, account_id, module, slot_index, object_key, original_file_name, media_type, file_size_bytes, created_at_utc, updated_at_utc)
            VALUES
            ('{Guid.NewGuid()}', '{profileAHobbies}', '{accountA}', 'hobbies', 1, 'private/a-hobbies-1', 'a1.jpg', 'image/jpeg', 1024, '{now:O}', '{now:O}'),
            ('{Guid.NewGuid()}', '{profileALearning}', '{accountA}', 'learning', 1, 'private/a-learning-1', 'a2.jpg', 'image/jpeg', 1024, '{now:O}', '{now:O}'),
            ('{Guid.NewGuid()}', '{profileBHobbies}', '{accountB}', 'hobbies', 1, 'private/b-hobbies-1', 'b1.jpg', 'image/jpeg', 1024, '{now:O}', '{now:O}');
            """);

        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_schema_privilege('public', 'andril_identity', 'USAGE')"));

        foreach (var table in new[]
        {
            "accounts", "account_language_preferences", "account_demographics",
            "account_policy_records", "account_starter_memberships",
            "private_module_profiles", "private_profile_photos",
            "account_profile_locations", "profile_additional_photos",
            "account_privacy_settings", "admin_permission_grants", "admin_permission_grant_audit"
        })
        {
            Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
                $"SELECT has_table_privilege('public', 'andril_identity.{table}', 'SELECT')"));
            Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
                $"SELECT relrowsecurity FROM pg_catalog.pg_class WHERE oid = 'andril_identity.{table}'::regclass"));
        }

        // The additive Accounts grant migration introduces four narrowly scoped
        // policies on each of these three tables. Photos still have none.
        // Verify exact policy names, commands, mode and dedicated runtime role;
        // do not simply accept any twelve policies or relax the denial checks.
        Assert.Equal(12L, await fixture.ScalarAsync<long>(fixture.OwnerConnection, """
            SELECT count(*) FROM pg_policies
            WHERE schemaname = 'andril_identity'
              AND tablename IN ('account_policy_records', 'account_starter_memberships',
                                'private_module_profiles', 'private_profile_photos')
            """));
        Assert.Equal(12L, await fixture.ScalarAsync<long>(fixture.OwnerConnection, """
            SELECT count(*) FROM pg_policies
            WHERE schemaname = 'andril_identity'
              AND tablename IN ('account_policy_records', 'account_starter_memberships', 'private_module_profiles')
              AND roles = ARRAY['andril_accounts_runtime']::name[]
              AND (policyname, permissive, cmd) IN (
                  ('accounts_runtime_bound_read', 'PERMISSIVE', 'SELECT'),
                  ('accounts_runtime_bound_insert', 'PERMISSIVE', 'INSERT'),
                  ('accounts_runtime_bound_update', 'PERMISSIVE', 'UPDATE'),
                  ('accounts_runtime_guard', 'RESTRICTIVE', 'ALL'))
            """));

        await fixture.ExecOwnerAsync($"""
            GRANT USAGE ON SCHEMA andril_identity TO "{fixture.RuntimeRole}";
            GRANT SELECT ON andril_identity.accounts,
                andril_identity.private_module_profiles,
                andril_identity.account_language_preferences,
                andril_identity.account_privacy_settings,
                andril_identity.account_profile_locations,
                andril_identity.profile_additional_photos,
                andril_identity.admin_permission_grants TO "{fixture.RuntimeRole}";
            CREATE POLICY test_accounts_subject ON andril_identity.accounts FOR SELECT TO "{fixture.RuntimeRole}"
                USING (supabase_user_id = nullif(current_setting('andril.subject', true), '')::uuid);
            """);

        await using var runtime = new NpgsqlConnection(fixture.RuntimeConnection);
        await runtime.OpenAsync();

        // Missing verified subject -> all session-scoped tables fail closed even if account + module are set.
        await using (var noSubjectTx = await runtime.BeginTransactionAsync())
        {
            await ExecAsync(runtime, $"SELECT set_config('andril.account', '{accountA}', true), set_config('andril.module', 'hobbies', true)", noSubjectTx);
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.account_profile_locations", noSubjectTx));
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.profile_additional_photos", noSubjectTx));
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.account_privacy_settings", noSubjectTx));
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.account_language_preferences", noSubjectTx));
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.private_module_profiles", noSubjectTx));
            await noSubjectTx.RollbackAsync();
        }

        // Mismatched subject -> denied even for valid account + module.
        await using (var wrongSubjectTx = await runtime.BeginTransactionAsync())
        {
            await ExecAsync(runtime, $"SELECT set_config('andril.subject', '{subjectB}', true), set_config('andril.account', '{accountA}', true), set_config('andril.module', 'hobbies', true)", wrongSubjectTx);
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.account_profile_locations", wrongSubjectTx));
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.profile_additional_photos", wrongSubjectTx));
            Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.account_privacy_settings", wrongSubjectTx));
            await wrongSubjectTx.RollbackAsync();
        }

        // Verified subjectA + accountA + hobbies -> sees only accountA's hobbies location/photo (cross-module learning & accountB denied).
        await using var tx = await runtime.BeginTransactionAsync();
        await ExecAsync(runtime, $"SELECT set_config('andril.subject', '{subjectA}', true), set_config('andril.account', '{accountA}', true), set_config('andril.module', 'hobbies', true)", tx);

        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.account_profile_locations", tx));
        Assert.Equal("Colombo", await ScalarQueryAsync<string>(runtime, "SELECT city FROM andril_identity.account_profile_locations", tx));
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.profile_additional_photos", tx));
        Assert.Equal("private/a-hobbies-1", await ScalarQueryAsync<string>(runtime, "SELECT object_key FROM andril_identity.profile_additional_photos", tx));
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.account_privacy_settings", tx));
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.account_language_preferences", tx));
        Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.private_module_profiles", tx));
        Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.admin_permission_grants", tx));
        await tx.CommitAsync();

        var deniedAudit = await Assert.ThrowsAsync<PostgresException>(() =>
            ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.admin_permission_grant_audit"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, deniedAudit.SqlState);
    }

    [LocalPostgresFact]
    public async Task Economy_RestrictedRole_EnforcesPublicRevocationFinanceAccountsAndPreservesNoForceEntitlements()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        await using (var accounts = fixture.OpenAccounts(fixture.OwnerConnection))
            await accounts.Database.MigrateAsync();
        await using (var economy = fixture.OpenEconomy(fixture.OwnerConnection))
            await economy.Database.MigrateAsync();

        var entitlementSql = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "install-canonical-entitlements.sql"));
        await fixture.ExecOwnerAsync(entitlementSql);

        var subjectA = Guid.NewGuid();
        var accA = Guid.NewGuid();
        var accB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_identity.accounts (id, supabase_user_id, created_at_utc, updated_at_utc)
            VALUES ('{accA}', '{subjectA}', '{now:O}', '{now:O}'), ('{accB}', '{Guid.NewGuid()}', '{now:O}', '{now:O}');
            INSERT INTO andril_economy.coin_wallets (account_id, balance, concurrency_version, created_at_utc, updated_at_utc)
            VALUES ('{accA}', 100, 1, '{now:O}', '{now:O}'), ('{accB}', 200, 1, '{now:O}', '{now:O}');
            INSERT INTO andril_economy.premium_entitlements (account_id, tier, is_active, expires_at_utc, provider, external_subscription_id, created_at_utc, updated_at_utc)
            VALUES ('{accA}', 1, true, '{now.AddDays(30):O}', 'stripe', 'sub_test_a', '{now:O}', '{now:O}');
            """);

        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_schema_privilege('public', 'andril_economy', 'USAGE')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_economy.coin_wallets', 'SELECT')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_economy.coin_transactions', 'SELECT')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_economy.premium_entitlements', 'SELECT')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_economy.premium_entitlement_transitions', 'SELECT')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_function_privilege('public', 'andril_economy.apply_subscription_transition(uuid,uuid,timestamptz,integer,timestamptz,text,text)', 'EXECUTE')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_function_privilege('public', 'andril_economy.subscription_transition_revision(uuid)', 'EXECUTE')"));

        // Hard invariant from install-canonical-entitlements.sql: premium_entitlements MUST stay RLS enabled WITHOUT FORCE.
        Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT relrowsecurity AND NOT relforcerowsecurity FROM pg_catalog.pg_class WHERE oid = 'andril_economy.premium_entitlements'::regclass"));
        Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT relrowsecurity FROM pg_catalog.pg_class WHERE oid = 'andril_economy.premium_entitlement_transitions'::regclass"));

        await fixture.ExecOwnerAsync($"""
            GRANT USAGE ON SCHEMA andril_economy TO "{fixture.RuntimeRole}";
            GRANT SELECT ON andril_economy.coin_wallets, andril_economy.coin_transactions, andril_economy.gift_transactions TO "{fixture.RuntimeRole}";
            """);

        await using var runtime = new NpgsqlConnection(fixture.RuntimeConnection);
        await runtime.OpenAsync();
        Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_economy.coin_wallets"));

        var deniedEntitlementRead = await Assert.ThrowsAsync<PostgresException>(() =>
            ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_economy.premium_entitlements"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, deniedEntitlementRead.SqlState);

        var deniedTransitionExec = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(runtime, $"SELECT andril_economy.subscription_transition_revision('{subjectA}'::uuid)"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, deniedTransitionExec.SqlState);

        // Even if SELECT is mistakenly granted on premium_entitlements, RLS returns 0 rows.
        await fixture.ExecOwnerAsync($"GRANT SELECT ON andril_economy.premium_entitlements TO \"{fixture.RuntimeRole}\";");
        Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_economy.premium_entitlements"));

        await using var tx = await runtime.BeginTransactionAsync();
        await ExecAsync(runtime, $"SELECT set_config('andril.finance_accounts', '{{{accA}}}', true)", tx);
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_economy.coin_wallets", tx));
        Assert.Equal(100L, await ScalarQueryAsync<long>(runtime, "SELECT balance FROM andril_economy.coin_wallets", tx));
        await tx.CommitAsync();
    }

    private static async Task<T> ScalarQueryAsync<T>(NpgsqlConnection conn, string sql, NpgsqlTransaction? tx = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        var val = await cmd.ExecuteScalarAsync();
        return (T)val!;
    }

    private static async Task ExecAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction? tx = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<int> ExecCountAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction? tx = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        return await cmd.ExecuteNonQueryAsync();
    }

    internal sealed class RestrictedFixture : IAsyncDisposable
    {
        private readonly string _maintenance;
        private readonly string _dbName;
        private readonly string _ownerRole;
        private readonly string _issuerRole;
        private readonly string _accountsRole;
        private bool _createdDb;
        internal string RuntimeRole { get; }
        internal string IssuerRole => _issuerRole;
        internal string AccountsRole => _accountsRole;
        internal string OwnerConnection { get; }
        internal string RuntimeConnection { get; }
        internal string IssuerConnection { get; }
        internal string AccountsConnection { get; }
        internal string AdminConnection => new NpgsqlConnectionStringBuilder(_maintenance)
        {
            Database = _dbName
        }.ConnectionString;

        private RestrictedFixture(string maintenance, string dbName, string ownerRole, string runtimeRole,
            string issuerRole, string accountsRole, string ownerConn, string runtimeConn, string issuerConn,
            string accountsConn)
        {
            _maintenance = maintenance;
            _dbName = dbName;
            _ownerRole = ownerRole;
            _issuerRole = issuerRole;
            _accountsRole = accountsRole;
            RuntimeRole = runtimeRole;
            OwnerConnection = ownerConn;
            RuntimeConnection = runtimeConn;
            IssuerConnection = issuerConn;
            AccountsConnection = accountsConn;
        }

        internal static async Task<RestrictedFixture> CreateAsync()
        {
            var raw = Environment.GetEnvironmentVariable("ANDRIL_M2_TEST_POSTGRES");
            var settings = new NpgsqlConnectionStringBuilder(raw ?? throw new InvalidOperationException("ANDRIL_M2_TEST_POSTGRES is required."));
            if (settings.Host is not ("localhost" or "127.0.0.1" or "::1") || settings.Database != "postgres")
                throw new InvalidOperationException("Loopback disposable postgres maintenance DB is required.");

            settings.Pooling = false;
            settings.IncludeErrorDetail = false;
            var maintenance = settings.ConnectionString;
            var suffix = Guid.NewGuid().ToString("N");
            var dbName = $"andril_m2_test_{suffix}";
            var ownerRole = $"m2_migrate_{suffix}";
            var runtimeRole = $"m2_runtime_{suffix}";
            var issuerRole = $"m2_issuer_{suffix}";
            var accountsRole = $"m2_accounts_{suffix}";
            var ownerPw = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var runtimePw = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var issuerPw = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var accountsPw = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

            await using var admin = new NpgsqlConnection(maintenance);
            await admin.OpenAsync();

            var createdDb = false;
            try
            {
                await using (var cmd = new NpgsqlCommand($"""
                    CREATE ROLE "{ownerRole}" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS PASSWORD '{ownerPw}';
                    CREATE ROLE "{runtimeRole}" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS PASSWORD '{runtimePw}';
                    CREATE ROLE "{issuerRole}" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS PASSWORD '{issuerPw}';
                    CREATE ROLE "{accountsRole}" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS PASSWORD '{accountsPw}';
                    GRANT "{ownerRole}" TO CURRENT_USER WITH SET TRUE, INHERIT FALSE;
                    GRANT "{runtimeRole}" TO CURRENT_USER WITH SET TRUE, INHERIT FALSE;
                    GRANT "{issuerRole}" TO CURRENT_USER WITH SET TRUE, INHERIT FALSE;
                    GRANT "{accountsRole}" TO CURRENT_USER WITH SET TRUE, INHERIT FALSE;
                    """, admin))
                {
                    await cmd.ExecuteNonQueryAsync();
                }

                await using (var cmd = new NpgsqlCommand($"CREATE DATABASE \"{dbName}\" OWNER \"{ownerRole}\" TEMPLATE template0", admin))
                    await cmd.ExecuteNonQueryAsync();
                createdDb = true;

                var ownerBuilder = new NpgsqlConnectionStringBuilder(maintenance) { Database = dbName, Username = ownerRole, Password = ownerPw };
                var runtimeBuilder = new NpgsqlConnectionStringBuilder(maintenance) { Database = dbName, Username = runtimeRole, Password = runtimePw };
                var issuerBuilder = new NpgsqlConnectionStringBuilder(maintenance) { Database = dbName, Username = issuerRole, Password = issuerPw };
                var accountsBuilder = new NpgsqlConnectionStringBuilder(maintenance) { Database = dbName, Username = accountsRole, Password = accountsPw };
                var f = new RestrictedFixture(maintenance, dbName, ownerRole, runtimeRole, issuerRole, accountsRole,
                    ownerBuilder.ConnectionString, runtimeBuilder.ConnectionString,
                    issuerBuilder.ConnectionString, accountsBuilder.ConnectionString)
                {
                    _createdDb = createdDb
                };
                await f.ExecOwnerAsync($"REVOKE ALL ON DATABASE \"{dbName}\" FROM PUBLIC; GRANT CONNECT ON DATABASE \"{dbName}\" TO \"{runtimeRole}\", \"{issuerRole}\", \"{accountsRole}\";");
                await DatabaseDeploymentPlan.EnsureDisposableAuthSessionsStubAsync(
                    f.OwnerConnection,
                    CancellationToken.None,
                    ownerRole);
                return f;
            }
            catch
            {
                if (createdDb)
                    await DisposablePostgresCleanup.DrainAndDropAsync(maintenance, dbName, ownerRole, null);
                await using var drop = new NpgsqlCommand($"DROP ROLE IF EXISTS \"{accountsRole}\"; DROP ROLE IF EXISTS \"{issuerRole}\"; DROP ROLE IF EXISTS \"{runtimeRole}\"; DROP ROLE IF EXISTS \"{ownerRole}\";", admin);
                await drop.ExecuteNonQueryAsync();
                throw;
            }
        }

        internal async Task ExecOwnerAsync(string sql)
        {
            await using var conn = new NpgsqlConnection(OwnerConnection);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        internal async Task<T> ScalarAsync<T>(string connStr, string sql)
        {
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            return (T)(await cmd.ExecuteScalarAsync())!;
        }

        internal HobbiesGalleryDbContext OpenGallery(string conn) => new(
            new DbContextOptionsBuilder<HobbiesGalleryDbContext>().UseNpgsql(conn, HobbiesDatabaseOptions.ConfigureGalleryHistory).Options);

        internal HobbiesMapDbContext OpenMap(string conn) => new(
            new DbContextOptionsBuilder<HobbiesMapDbContext>().UseNpgsql(conn, HobbiesDatabaseOptions.ConfigureMapHistory).Options);

        internal AccountsDbContext OpenAccounts(string conn) => new(
            new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(conn, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity")).Options);

        internal EconomyDbContext OpenEconomy(string conn) => new(
            new DbContextOptionsBuilder<EconomyDbContext>().UseNpgsql(conn, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy")).Options);

        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            if (_createdDb)
                await DisposablePostgresCleanup.DrainAndDropAsync(_maintenance, _dbName, _ownerRole, RuntimeConnection);

            await using var admin = new NpgsqlConnection(_maintenance);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP ROLE IF EXISTS \"{_accountsRole}\"; DROP ROLE IF EXISTS \"{_issuerRole}\"; DROP ROLE IF EXISTS \"{RuntimeRole}\"; DROP ROLE IF EXISTS \"{_ownerRole}\";", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
