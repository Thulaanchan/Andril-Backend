using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Deployment;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

/// <summary>
/// Safe, isolated, disposable PostgreSQL database fixture for Social integration testing.
/// Strictly restricted to local loopback connections against the 'postgres' maintenance database.
/// Creates an unpredictable uniquely-named database with the 'andril_social_test_' prefix,
/// executes migrations, and drops only that specific created database upon disposal.
/// Cleanup failures are observable and never silently suppressed.
/// </summary>
public sealed class LocalSocialQuestionnaireDatabase : IAsyncDisposable
{
    private sealed record FixtureScope(string CreationConnection, string CleanupConnection);

    private static readonly AsyncLocal<FixtureScope?> FixtureConnection = new();

    internal static IDisposable UseFixtureConnection(string connection, string cleanupConnection)
    {
        var creation = new NpgsqlConnectionStringBuilder(connection);
        var cleanup = new NpgsqlConnectionStringBuilder(cleanupConnection);
        ValidateSettings(creation);
        ValidateSettings(cleanup);
        if (!string.Equals(creation.Host, cleanup.Host, StringComparison.OrdinalIgnoreCase) || creation.Port != cleanup.Port)
            throw new InvalidOperationException("The fixture cleanup connection must target the same local server.");

        cleanup.Pooling = false;
        cleanup.IncludeErrorDetail = false;
        var previous = FixtureConnection.Value;
        FixtureConnection.Value = new FixtureScope(creation.ConnectionString, cleanup.ConnectionString);
        return new RestoreFixtureConnection(previous);
    }

    private sealed class RestoreFixtureConnection(FixtureScope? previous) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            if (disposed) return;
            FixtureConnection.Value = previous;
            disposed = true;
        }
    }

    public const string DatabasePrefix = "andril_social_test_";

    private readonly string _cleanupConnection;
    private readonly string _connection;
    private readonly string _databaseName;
    private readonly bool _databaseCreated;
    private int _disposed;

    public string DatabaseName => _databaseName;
    public string ConnectionString => _connection;
    public bool IsCreated => _databaseCreated;

    internal async Task<NpgsqlConnection> OpenCleanupAsync()
    {
        var settings = new NpgsqlConnectionStringBuilder(_cleanupConnection);
        ValidateSettings(settings);
        settings.Pooling = false; settings.IncludeErrorDetail = false;
        var connection = new NpgsqlConnection(settings.ConnectionString);
        try { await connection.OpenAsync(); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }

    internal async Task DropRuntimeRoleAsync(string role)
    {
        if (!_databaseCreated || !_databaseName.StartsWith(DatabasePrefix, StringComparison.Ordinal) ||
            !System.Text.RegularExpressions.Regex.IsMatch(role, "^[a-z_][a-z0-9_]*_[0-9a-f]{32}$"))
            throw new InvalidOperationException("Invalid disposable runtime-role cleanup scope.");
        await using var connection = new NpgsqlConnection(_connection);
        await connection.OpenAsync();
        await using var check = new NpgsqlCommand("""
            SELECT NOT rolcanlogin AND NOT rolsuper AND NOT rolbypassrls AND NOT rolcreatedb AND NOT rolcreaterole
                AND rolname<>current_user AND pg_has_role(current_user,oid,'SET')
            FROM pg_roles WHERE rolname=@role
            """, connection);
        check.Parameters.AddWithValue("role", role);
        var restricted = await check.ExecuteScalarAsync();
        if (restricted is null) return;
        if (restricted is not true) throw new InvalidOperationException("Runtime-role cleanup requires a restricted owned fixture role.");
        using var quoting = new NpgsqlCommandBuilder(); var name = quoting.QuoteIdentifier(role);
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // Only the existing grantor can revoke its grants. Enumerate the exact ACL entries
            // in this disposable database; never promote a role or bypass PostgreSQL ownership.
            await using var acl = new NpgsqlCommand("""
                SELECT statement FROM (
                    SELECT 1 AS priority,format('REVOKE ALL PRIVILEGES ON %s %I.%I FROM %I',
                        CASE WHEN c.relkind='S' THEN 'SEQUENCE' ELSE 'TABLE' END,n.nspname,c.relname,@role) AS statement
                    FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE c.relkind IN ('r','p','v','m','f','S') AND EXISTS
                        (SELECT FROM aclexplode(c.relacl) a JOIN pg_roles r ON r.oid=a.grantee WHERE r.rolname=@role)
                    UNION ALL
                    SELECT 2,format('REVOKE ALL PRIVILEGES (%I) ON TABLE %I.%I FROM %I',a.attname,n.nspname,c.relname,@role)
                    FROM pg_attribute a JOIN pg_class c ON c.oid=a.attrelid JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE a.attnum>0 AND NOT a.attisdropped AND EXISTS
                        (SELECT FROM aclexplode(a.attacl) x JOIN pg_roles r ON r.oid=x.grantee WHERE r.rolname=@role)
                    UNION ALL
                    SELECT 3,format('REVOKE ALL PRIVILEGES ON FUNCTION %I.%I(%s) FROM %I',
                        n.nspname,p.proname,pg_get_function_identity_arguments(p.oid),@role)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE EXISTS
                        (SELECT FROM aclexplode(p.proacl) a JOIN pg_roles r ON r.oid=a.grantee WHERE r.rolname=@role)
                    UNION ALL
                    SELECT 4,format('REVOKE ALL PRIVILEGES ON SCHEMA %I FROM %I',n.nspname,@role)
                    FROM pg_namespace n WHERE EXISTS
                        (SELECT FROM aclexplode(n.nspacl) a JOIN pg_roles r ON r.oid=a.grantee WHERE r.rolname=@role)
                ) grants ORDER BY priority,statement
                """, connection, transaction);
            acl.Parameters.AddWithValue("role", role);
            var statements = new System.Collections.Generic.List<string>();
            await using (var reader = await acl.ExecuteReaderAsync())
                while (await reader.ReadAsync()) statements.Add(reader.GetString(0));
            foreach (var statement in statements)
            {
                await using var revoke = new NpgsqlCommand(statement, connection, transaction);
                await revoke.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        await using var drop = new NpgsqlCommand("DROP ROLE " + name, connection);
        await drop.ExecuteNonQueryAsync();
    }

    private LocalSocialQuestionnaireDatabase(
        string cleanupConnection,
        string connection,
        string databaseName,
        bool databaseCreated)
    {
        _cleanupConnection = cleanupConnection;
        _connection = connection;
        _databaseName = databaseName;
        _databaseCreated = databaseCreated;
    }

    /// <summary>
    /// Validates connection settings to guarantee strict local loopback isolation
    /// and prevent targeting production, remote, or non-maintenance databases.
    /// </summary>
    public static void ValidateSettings(NpgsqlConnectionStringBuilder settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (string.IsNullOrWhiteSpace(settings.Host))
            throw new InvalidOperationException("PostgreSQL host must be specified.");

        if (settings.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new InvalidOperationException($"Remote or non-loopback host '{settings.Host}' is prohibited. Only local loopback connections are permitted.");

        if (!string.Equals(settings.Database, "postgres", StringComparison.Ordinal))
            throw new InvalidOperationException($"Maintenance database must be exactly 'postgres', found '{settings.Database}'.");
    }

    /// <summary>
    /// Creates a new disposable test database using the connection string configured in ANDRIL_M2_TEST_POSTGRES.
    /// </summary>
    public static async Task<LocalSocialQuestionnaireDatabase> CreateAsync(bool applySocialMigrations = true)
    {
        var scope = FixtureConnection.Value;
        var rawConnection = scope?.CreationConnection ?? Environment.GetEnvironmentVariable("ANDRIL_M2_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(rawConnection))
            throw new InvalidOperationException("ANDRIL_M2_TEST_POSTGRES environment variable is not configured.");

        var settings = new NpgsqlConnectionStringBuilder(rawConnection);
        ValidateSettings(settings);

        settings.Pooling = false;
        settings.IncludeErrorDetail = false;

        var admin = settings.ConnectionString;
        var uniqueName = DatabasePrefix + Guid.NewGuid().ToString("N");

        await using (var adminDb = new NpgsqlConnection(admin))
        {
            await adminDb.OpenAsync();
            await using var createCmd = new NpgsqlCommand($"CREATE DATABASE \"{uniqueName}\"", adminDb);
            await createCmd.ExecuteNonQueryAsync();
        }

        settings.Database = uniqueName;
        var database = new LocalSocialQuestionnaireDatabase(
            scope?.CleanupConnection ?? admin,
            settings.ConnectionString,
            uniqueName,
            databaseCreated: true);

        try
        {
            await DatabaseDeploymentPlan.EnsureDisposableAuthSessionsStubAsync(settings.ConnectionString);
            if (applySocialMigrations)
            {
                await database.ApplyAccountsMigrationsAsync();
                await database.ApplySocialMigrationsAsync();
            }

            return database;
        }
        catch (Exception initEx)
        {
            try
            {
                await database.DisposeAsync();
            }
            catch (Exception cleanupEx)
            {
                throw new AggregateException(
                    "Disposable test database initialization failed and secondary cleanup failed.",
                    initEx,
                    cleanupEx);
            }

            throw;
        }
    }

    /// <summary>
    /// Applies Social EF Core migrations to the disposable test database.
    /// </summary>
    public async Task ApplySocialMigrationsAsync()
    {
        await using var context = Open();
        await context.Database.MigrateAsync();
    }

    /// <summary>
    /// Applies Accounts EF Core migrations to support cross-module identity prerequisites.
    /// </summary>
    public async Task ApplyAccountsMigrationsAsync()
    {
        await using var context = OpenAccounts();
        await context.Database.MigrateAsync();
    }

    /// <summary>
    /// Opens an isolated <see cref="SocialDbContext"/> instance bound to this disposable database.
    /// </summary>
    public SocialDbContext Open(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql(_connection, npgsql =>
            {
                npgsql.MigrationsHistoryTable(
                    SocialDbContextFactory.MigrationsHistoryTableName,
                    SocialDbContext.Schema);
            })
            .AddInterceptors(interceptors)
            .Options;

        return new SocialDbContext(options);
    }

    /// <summary>
    /// Opens an isolated <see cref="AccountsDbContext"/> instance bound to this disposable database.
    /// </summary>
    public AccountsDbContext OpenAccounts(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql(_connection, npgsql =>
            {
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity");
            })
            .AddInterceptors(interceptors)
            .Options;

        return new AccountsDbContext(options);
    }

    /// <summary>
    /// Drops the generated disposable database with FORCE. Guarantees that only the database
    /// created by this instance is ever dropped. Cleanup failures are observable and reported.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (!_databaseCreated)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_databaseName) ||
            !_databaseName.StartsWith(DatabasePrefix, StringComparison.Ordinal) ||
            string.Equals(_databaseName, "postgres", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Safety violation: Refusing to drop database with unsafe identifier '{_databaseName}'.");
        }

        await using var adminDb = new NpgsqlConnection(_cleanupConnection);
        await adminDb.OpenAsync();
        // Test clients must already be disposed. Ordinary owner-authorized removal avoids
        // FORCE's additional backend-termination privileges and exposes leaked clients.
        await using var dropCmd = new NpgsqlCommand($"DROP DATABASE \"{_databaseName}\"", adminDb);
        await dropCmd.ExecuteNonQueryAsync();
    }
}

public sealed class LocalSocialQuestionnaireDatabaseSafetyTests
{
    [Theory]
    [InlineData("db.supabase.co")]
    [InlineData("192.168.1.100")]
    [InlineData("10.0.0.1")]
    [InlineData("remote-server.internal")]
    public void ValidateSettings_RejectsRemoteHosts(string remoteHost)
    {
        var settings = new NpgsqlConnectionStringBuilder($"Host={remoteHost};Database=postgres;Username=postgres;Password=test");
        var ex = Assert.Throws<InvalidOperationException>(() => LocalSocialQuestionnaireDatabase.ValidateSettings(settings));
        Assert.Contains("Remote or non-loopback host", ex.Message);
    }

    [Theory]
    [InlineData("andril_prod")]
    [InlineData("andril_dev")]
    [InlineData("template1")]
    [InlineData("social_db")]
    public void ValidateSettings_RejectsNonPostgresMaintenanceDatabase(string invalidDb)
    {
        var settings = new NpgsqlConnectionStringBuilder($"Host=localhost;Database={invalidDb};Username=postgres;Password=test");
        var ex = Assert.Throws<InvalidOperationException>(() => LocalSocialQuestionnaireDatabase.ValidateSettings(settings));
        Assert.Contains("Maintenance database must be exactly 'postgres'", ex.Message);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public void ValidateSettings_AcceptsLoopbackHosts(string loopbackHost)
    {
        var settings = new NpgsqlConnectionStringBuilder($"Host={loopbackHost};Database=postgres;Username=postgres;Password=test");
        LocalSocialQuestionnaireDatabase.ValidateSettings(settings);
    }
}
