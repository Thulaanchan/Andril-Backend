using System.Diagnostics;
using System.Text.RegularExpressions;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

internal static class DisposablePostgresCleanup
{
    internal static async Task DrainAndDropAsync(string adminConnection, string database, string? migrationRole = null)
    {
        var settings = new NpgsqlConnectionStringBuilder(adminConnection);
        if (settings.Host is not ("127.0.0.1" or "localhost" or "::1") || settings.Database != "postgres"
            || !Regex.IsMatch(database, "^andril_m2_test_[a-f0-9]{32}$")
            || (migrationRole is not null && !Regex.IsMatch(migrationRole, "^m2_migrate_[a-f0-9]{32}$")))
            throw new ArgumentException("Only this fixture's generated disposable database may be removed.");

        settings.Pooling = false;
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        await using var count = new NpgsqlCommand("""
            SELECT count(*) FROM pg_stat_activity
            WHERE datname=@database AND backend_type='client backend'
            """, admin) { CommandTimeout = 5 };
        count.Parameters.AddWithValue("database", database);
        var elapsed = Stopwatch.StartNew();
        while ((long)(await count.ExecuteScalarAsync())! > 0)
        {
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(5))
                throw new TimeoutException("Disposable fixture connections did not close before the cleanup deadline.");
            await Task.Delay(50);
        }

        // Pool disposal initiates asynchronous backend exit. Forced termination can
        // race an exiting backend's role reset, yielding an unrelated 42501. Drain
        // first, then use the database owner's ordinary DROP. No signal privilege,
        // elevated runtime role, broad termination or swallowed cleanup failure.
        using var identifiers = new NpgsqlCommandBuilder();
        if (migrationRole is not null)
        {
            await using var role = new NpgsqlCommand("SET ROLE " + identifiers.QuoteIdentifier(migrationRole), admin);
            await role.ExecuteNonQueryAsync();
        }
        await using var drop = new NpgsqlCommand("DROP DATABASE " + identifiers.QuoteIdentifier(database), admin)
        { CommandTimeout = 10 };
        await drop.ExecuteNonQueryAsync();
    }
}

public sealed class DisposablePostgresCleanupSafetyTests
{
    [Fact]
    public async Task NonDisposableTargetsAreRejectedBeforeOpeningAConnection()
    {
        var generated = "andril_m2_test_" + Guid.NewGuid().ToString("N");
        foreach (var target in new[] { "postgres", "andril", generated + ";DROP DATABASE postgres", "andril_m2_test_not_a_uuid" })
            await Assert.ThrowsAsync<ArgumentException>(() => DisposablePostgresCleanup.DrainAndDropAsync(
                "Host=127.0.0.1;Database=postgres;Username=unused", target));
        await Assert.ThrowsAsync<ArgumentException>(() => DisposablePostgresCleanup.DrainAndDropAsync(
            "Host=example.invalid;Database=postgres;Username=unused", generated));
        await Assert.ThrowsAsync<ArgumentException>(() => DisposablePostgresCleanup.DrainAndDropAsync(
            "Host=127.0.0.1;Database=production;Username=unused", generated));
        await Assert.ThrowsAsync<ArgumentException>(() => DisposablePostgresCleanup.DrainAndDropAsync(
            "Host=127.0.0.1;Database=postgres;Username=unused", generated, "postgres"));
    }
}
