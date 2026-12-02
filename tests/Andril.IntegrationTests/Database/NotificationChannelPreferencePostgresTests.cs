using Andril.Communication.Notifications;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Communication;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class NotificationChannelPreferencePostgresTests
{
    [LocalPostgresFact]
    public async Task ExplicitPreferencesPersistAcrossConnectionsAndDenyForeignInactiveAndUnderageScopes()
    {
        await using var fixture = await SocialLifecycleDatabase.CreateAsync();
        var options = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(fixture.Database.ConnectionString, n =>
                n.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications")).Options;
        await using (var migrator = new NotificationsDbContext(options))
            await migrator.Database.MigrateAsync();

        var role = "notif_prefs_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        await using (var owner = new NpgsqlConnection(fixture.Database.ConnectionString))
        {
            await owner.OpenAsync();
            await using var grant = new NpgsqlCommand($"""
                CREATE ROLE "{role}" LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS;
                GRANT USAGE ON SCHEMA andril_notifications TO "{role}";
                GRANT EXECUTE ON FUNCTION andril_notifications.read_channel_preferences(varchar,uuid) TO "{role}";
                GRANT EXECUTE ON FUNCTION andril_notifications.set_channel_preferences(uuid,varchar,uuid,boolean,boolean,boolean) TO "{role}";
                """, owner);
            await grant.ExecuteNonQueryAsync();
        }
        var restricted = new NpgsqlConnectionStringBuilder(fixture.Database.ConnectionString)
            { Username = role, Password = password, Pooling = false }.ConnectionString;
        var restrictedOptions = new DbContextOptionsBuilder<NotificationsDbContext>().UseNpgsql(restricted).Options;

        foreach (var (module, key) in new[] {
            (NotificationModule.Learning, "learning"), (NotificationModule.Hobbies, "hobbies"),
            (NotificationModule.Social, "social") })
        {
            var actor = await SocialQuestionnaireHttpPostgresTests.SeedAsync(fixture, module: key);
            var foreign = await SocialQuestionnaireHttpPostgresTests.SeedAsync(fixture, module: key);
            await using var accounts = fixture.Database.OpenAccounts();
            await accounts.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states(account_id,state,revision,changed_at_utc)
                VALUES ({actor.Account},'Active',1,CURRENT_TIMESTAMP),
                       ({foreign.Account},'Active',1,CURRENT_TIMESTAMP);
                """);
            var scope = new NotificationModuleScope(module, actor.Profile);
            await using (var db = new NotificationsDbContext(restrictedOptions))
            {
                var store = new PostgresNotificationChannelPreferenceStore(db);
                Assert.Null(await store.GetForScopeAsync(scope));
                Assert.False(await store.SetAsync(foreign.Account, scope, true, true, true));
                Assert.False(await store.SetAsync(Guid.Empty, scope, true, true, true));
                Assert.True(await store.SetAsync(actor.Account, scope, true, true, false));
                Assert.Null(await store.GetForScopeAsync(new NotificationModuleScope(
                    module == NotificationModule.Learning ? NotificationModule.Hobbies : NotificationModule.Learning,
                    actor.Profile)));
            }
            // A fresh connection observes the persisted choice; no process-local cache.
            await using (var db = new NotificationsDbContext(restrictedOptions))
            {
                var store = new PostgresNotificationChannelPreferenceStore(db);
                var state = await store.GetForScopeAsync(scope);
                Assert.NotNull(state);
                Assert.True(state!.InAppEnabled);
                Assert.True(state.PushEnabled);
                Assert.False(state.EmailEnabled);
                Assert.True(await store.SetAsync(actor.Account, scope, false, false, false));
                Assert.False((await store.GetForScopeAsync(scope))!.PushEnabled);

                await accounts.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE andril_identity.account_module_lifecycles SET state = 'inactive', revision = revision + 1
                    WHERE account_id = {actor.Account} AND module = {key};
                    """);
                Assert.Null(await store.GetForScopeAsync(scope));
                Assert.False(await store.SetAsync(actor.Account, scope, true, true, true));
            }
        }

        foreach (var (minor, optedIn) in new[] { (true, true), (false, false) })
        {
            var actor = await SocialQuestionnaireHttpPostgresTests.SeedAsync(fixture, minor: minor, optedIn: optedIn);
            await using var accounts = fixture.Database.OpenAccounts();
            await accounts.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states(account_id,state,revision,changed_at_utc)
                VALUES ({actor.Account},'Active',1,CURRENT_TIMESTAMP);
                """);
            await using var db = new NotificationsDbContext(restrictedOptions);
            Assert.False(await new PostgresNotificationChannelPreferenceStore(db).SetAsync(
                actor.Account, new NotificationModuleScope(NotificationModule.Social, actor.Profile), true, true, true));
        }

        await using (var connection = new NpgsqlConnection(restricted))
        {
            await connection.OpenAsync();
            foreach (var sql in new[] {
                "SELECT * FROM andril_notifications.channel_preferences",
                "SELECT andril_notifications.channel_preference_scope_active('social', gen_random_uuid())" })
            {
                await using var command = new NpgsqlCommand(sql, connection);
                var denied = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            }
        }
    }
}
