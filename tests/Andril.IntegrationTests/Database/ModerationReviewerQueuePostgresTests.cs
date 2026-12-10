using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class ModerationReviewerQueuePostgresTests
{
    [LocalPostgresFact]
    public async Task RestrictedRole_QueueRequiresActiveModuleGrantAndReturnsBoundedMetadataOnly()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        var connection = store.Database.ConnectionString;
        await using (var economy = new EconomyDbContext(new DbContextOptionsBuilder<EconomyDbContext>()
            .UseNpgsql(connection, p => p.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy")).Options))
            await economy.Database.MigrateAsync();
        await using (var authority = new FinancialAuthorityDbContext(new DbContextOptionsBuilder<FinancialAuthorityDbContext>()
            .UseNpgsql(connection, p => p.MigrationsHistoryTable(FinancialAuthorityDbContext.History, FinancialAuthorityDbContext.Schema)).Options))
            await authority.Database.MigrateAsync();
        await using (var runtime = new SocialRuntimeDbContext(new DbContextOptionsBuilder<SocialRuntimeDbContext>()
            .UseNpgsql(connection).Options))
            await runtime.Database.MigrateAsync();

        var reviewer = await store.SeedAsync();
        var outsider = await store.SeedAsync();
        var revision = Guid.NewGuid();
        var newest = Guid.NewGuid();
        var oldest = Guid.NewGuid();
        var learning = Guid.NewGuid();
        var role = "moderation_queue_" + Guid.NewGuid().ToString("N")[..10];
        var password = Guid.NewGuid().ToString("N");

        await using (var owner = new NpgsqlConnection(connection))
        {
            await owner.OpenAsync();
            await using var cmd = new NpgsqlCommand($"""
                CREATE ROLE "{role}" LOGIN PASSWORD '{password}' NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
                GRANT USAGE ON SCHEMA andril_moderation TO "{role}";
                GRANT EXECUTE ON FUNCTION andril_moderation.read_reviewer_case_queue(uuid,text,integer),
                    andril_moderation.reviewer_queue_grant_current(uuid,text,uuid) TO "{role}";
                INSERT INTO andril_moderation.reviewer_grants(
                    reviewer_account_id,module,grant_revision,can_inspect_metadata,is_active,updated_at_utc)
                VALUES (@reviewer,'social',@revision,true,true,CURRENT_TIMESTAMP),
                       (@reviewer,'hobbies',@hobbyRevision,true,true,CURRENT_TIMESTAMP);
                INSERT INTO andril_moderation.cases(
                    case_id,source_report_id,module,target_resource_id,target_resource_type,
                    minimized_summary_digest,state,case_revision,assignment_revision,evidence_revision,created_at_utc)
                VALUES (@oldest,@oldReport,'social',@oldTarget,'profile','private-old',1,1,1,1,CURRENT_TIMESTAMP - interval '2 days'),
                       (@newest,@newReport,'social',@newTarget,'profile','private-new',1,1,1,1,CURRENT_TIMESTAMP - interval '1 day'),
                       (@learning,@learnReport,'learning',@learnTarget,'profile','private-learning',1,1,1,1,CURRENT_TIMESTAMP);
                """, owner);
            cmd.Parameters.AddWithValue("reviewer", reviewer.Account);
            cmd.Parameters.AddWithValue("revision", revision);
            cmd.Parameters.AddWithValue("hobbyRevision", Guid.NewGuid());
            cmd.Parameters.AddWithValue("oldest", oldest);
            cmd.Parameters.AddWithValue("newest", newest);
            cmd.Parameters.AddWithValue("learning", learning);
            cmd.Parameters.AddWithValue("oldReport", Guid.NewGuid());
            cmd.Parameters.AddWithValue("newReport", Guid.NewGuid());
            cmd.Parameters.AddWithValue("learnReport", Guid.NewGuid());
            cmd.Parameters.AddWithValue("oldTarget", Guid.NewGuid());
            cmd.Parameters.AddWithValue("newTarget", Guid.NewGuid());
            cmd.Parameters.AddWithValue("learnTarget", Guid.NewGuid());
            await cmd.ExecuteNonQueryAsync();
        }

        var restrictedSettings = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = password,
            Pooling = false
        };
        await using var restricted = new NpgsqlConnection(restrictedSettings.ConnectionString);
        await restricted.OpenAsync();
        await using (var identity = new NpgsqlCommand("""
            SELECT current_user, rolsuper, rolbypassrls,
                has_table_privilege(current_user,'andril_moderation.cases','SELECT'),
                has_table_privilege(current_user,'andril_moderation.reviewer_grants','SELECT'),
                has_function_privilege(current_user,'andril_moderation.read_reviewer_case_queue(uuid,text,integer)','EXECUTE')
            FROM pg_roles WHERE rolname = current_user
            """, restricted))
        await using (var reader = await identity.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(role, reader.GetString(0));
            Assert.False(reader.GetBoolean(1));
            Assert.False(reader.GetBoolean(2));
            Assert.False(reader.GetBoolean(3));
            Assert.False(reader.GetBoolean(4));
            Assert.True(reader.GetBoolean(5));
        }

        async Task<List<(Guid? CaseId, Guid GrantRevision)>> Read(Guid account, string module, int limit)
        {
            await using var query = new NpgsqlCommand("""
                SELECT case_id,grant_revision FROM andril_moderation.read_reviewer_case_queue(@account,@module,@limit)
                """, restricted);
            query.Parameters.AddWithValue("account", account);
            query.Parameters.AddWithValue("module", module);
            query.Parameters.AddWithValue("limit", limit);
            var rows = new List<(Guid?, Guid)>();
            await using var reader = await query.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add((reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.GetGuid(1)));
            return rows;
        }

        await using (var shape = new NpgsqlCommand("SELECT * FROM andril_moderation.read_reviewer_case_queue(@account,'social',1)", restricted))
        {
            shape.Parameters.AddWithValue("account", reviewer.Account);
            await using var reader = await shape.ExecuteReaderAsync();
            var fields = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            Assert.DoesNotContain(fields, field => field.Contains("evidence", StringComparison.OrdinalIgnoreCase) &&
                field != "evidence_revision");
            Assert.DoesNotContain(fields, field => field.Contains("target_resource", StringComparison.OrdinalIgnoreCase) ||
                field.Contains("summary_digest", StringComparison.OrdinalIgnoreCase));
        }
        Assert.Empty(await Read(outsider.Account, "social", 25));
        Assert.Empty(await Read(reviewer.Account, "learning", 25));
        Assert.Empty(await Read(reviewer.Account, "invalid", 25));
        Assert.Empty(await Read(reviewer.Account, "social", 0));
        Assert.Empty(await Read(reviewer.Account, "social", 51));
        var empty = Assert.Single(await Read(reviewer.Account, "hobbies", 25));
        Assert.Null(empty.CaseId);
        var bounded = await Read(reviewer.Account, "social", 1);
        Assert.Equal(newest, Assert.Single(bounded).CaseId);
        var ordered = await Read(reviewer.Account, "social", 25);
        Assert.Equal(new Guid?[] { newest, oldest }, ordered.Select(row => row.CaseId));
        Assert.All(ordered, row => Assert.Equal(revision, row.GrantRevision));
        await using (var direct = new NpgsqlCommand("SELECT case_id FROM andril_moderation.cases", restricted))
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(() => direct.ExecuteScalarAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }

        await using (var owner = new NpgsqlConnection(connection))
        {
            await owner.OpenAsync();
            await using var revoke = new NpgsqlCommand("""
                UPDATE andril_moderation.reviewer_grants
                SET grant_revision=@next, is_active=false, updated_at_utc=CURRENT_TIMESTAMP
                WHERE reviewer_account_id=@reviewer AND module='social'
                """, owner);
            revoke.Parameters.AddWithValue("next", Guid.NewGuid());
            revoke.Parameters.AddWithValue("reviewer", reviewer.Account);
            await revoke.ExecuteNonQueryAsync();
        }
        Assert.Empty(await Read(reviewer.Account, "social", 25));
        await using (var check = new NpgsqlCommand("""
            SELECT andril_moderation.reviewer_queue_grant_current(@account,'social',@revision)
            """, restricted))
        {
            check.Parameters.AddWithValue("account", reviewer.Account);
            check.Parameters.AddWithValue("revision", revision);
            Assert.False((bool)(await check.ExecuteScalarAsync())!);
        }
    }
}
