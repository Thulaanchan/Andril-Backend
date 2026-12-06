using System.Security.Cryptography;
using Andril.Persistence.Deployment;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class DeploymentRoleConnectionPostgresTests
{
    [LocalPostgresFact]
    public async Task DedicatedLogin_SelectsAndVerifiesEachOwnerOnEveryPhysicalConnection()
    {
        var raw = Environment.GetEnvironmentVariable("ANDRIL_M2_TEST_POSTGRES")
            ?? throw new InvalidOperationException("Disposable local PostgreSQL connection is required.");
        var adminSettings = new NpgsqlConnectionStringBuilder(raw);
        if (adminSettings.Host is not ("localhost" or "127.0.0.1" or "::1") || adminSettings.Database != "postgres")
            throw new InvalidOperationException("Only a disposable loopback PostgreSQL instance is allowed.");
        await using var admin = new NpgsqlConnection(adminSettings.ConnectionString);
        await admin.OpenAsync();
        var rolePassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        await using (var check = new NpgsqlCommand("SELECT count(*) FROM pg_roles WHERE rolname IN ('andril_deployment_migrator','andril_accounts_migrator','andril_application_owner')", admin))
            Assert.Equal(0L, await check.ExecuteScalarAsync());
        try
        {
            await using (var create = new NpgsqlCommand($"""
                CREATE ROLE andril_accounts_migrator NOLOGIN;
                CREATE ROLE andril_application_owner NOLOGIN;
                CREATE ROLE andril_deployment_migrator LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS PASSWORD '{rolePassword}';
                GRANT andril_accounts_migrator, andril_application_owner TO andril_deployment_migrator WITH SET TRUE, INHERIT FALSE;
                """, admin))
                await create.ExecuteNonQueryAsync();

            var loginSettings = new NpgsqlConnectionStringBuilder(adminSettings.ConnectionString)
            {
                Username = "andril_deployment_migrator",
                Password = rolePassword,
                Pooling = false
            };
            foreach (var track in new[] { DatabaseDeploymentPlan.OrderedTracks[0], DatabaseDeploymentPlan.OrderedTracks[1], DatabaseDeploymentPlan.OrderedTracks[0] })
            {
                await using var selected = await DatabaseDeploymentPlan.OpenTrackConnectionAsync(loginSettings.ConnectionString, track, CancellationToken.None);
                await using var identity = new NpgsqlCommand("SELECT current_user::text, session_user::text", selected);
                await using var reader = await identity.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(track.Order == 1 ? "andril_accounts_migrator" : "andril_application_owner", reader.GetString(0));
                Assert.Equal("andril_deployment_migrator", reader.GetString(1));
            }
            await using var fresh = new NpgsqlConnection(loginSettings.ConnectionString);
            await fresh.OpenAsync();
            await using var noLeak = new NpgsqlCommand("SELECT current_user::text = 'andril_deployment_migrator'", fresh);
            Assert.Equal(true, await noLeak.ExecuteScalarAsync());
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand("DROP ROLE IF EXISTS andril_deployment_migrator; DROP ROLE IF EXISTS andril_accounts_migrator; DROP ROLE IF EXISTS andril_application_owner;", admin);
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
