using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Andril.Persistence.Deployment;
using Microsoft.EntityFrameworkCore;
using Npgsql;

// Do not route secrets through command-line arguments, configuration files or stdout.
try
{
    if (args is ["--print-deployment-inputs", var printSql])
    {
        Console.WriteLine(await AcceptedDeploymentInputs.PrintAsync(printSql));
        return 0;
    }
    if (args is ["--verify-deployment-inputs", var inputManifest, var digest, var verifySql])
    {
        await AcceptedDeploymentInputs.VerifyAsync(inputManifest, digest, verifySql,
            AcceptedDeploymentBaselines.HostedInputManifestMigrationCount);
        Console.WriteLine($"Accepted deployment inputs verified: 20 tracks / {AcceptedDeploymentBaselines.HostedInputManifestMigrationCount} IDs.");
        return 0;
    }
    if (args is ["--verify-admin-correction-inputs", var adminManifest, var adminDigest, var adminSql])
    {
        await AcceptedDeploymentInputs.VerifyAsync(adminManifest, adminDigest, adminSql,
            AdminGrantCorrectionDeployment.ReviewedMigrationCount);
        Console.WriteLine("Admin correction input manifest verified offline.");
        return 0;
    }
    if (args is ["--verify-recovery-backup", var recoveryManifest])
    {
        await HostedMigrationGate.VerifyBackupAsync(recoveryManifest);
        Console.WriteLine("Recovery backup gate verified without a hosted connection.");
        return 0;
    }
    if (args is ["--verify-deployment-inputs-local", var localManifest, var localDigest, var localSql])
    {
        await AcceptedDeploymentInputs.VerifyAsync(localManifest, localDigest, localSql,
            AcceptedDeploymentBaselines.LocalRehearsalInputMigrationCount);
        Console.WriteLine($"Local deployment input gate verified: 20 tracks / {AcceptedDeploymentBaselines.LocalRehearsalInputMigrationCount} IDs.");
        return 0;
    }
    if (args is ["--verify-offline"] or ["--verify-hosted-inventory"])
    {
        var result = DatabaseDeploymentPlan.VerifyAllTracksOffline();
        var inventory = DatabaseDeploymentPlan.GetCompiledMigrationInventory();
        foreach (var track in inventory.Tracks)
            Console.WriteLine($"{track.Order:D2} {track.Name}: {track.Count} migration IDs");
        var total = inventory.TotalMigrationIdCount;
        Console.WriteLine($"Tracks: {result.TrackCount}; migration IDs: {total}");
        foreach (var failure in result.FailedTracks)
            Console.Error.WriteLine(failure);
        if (!result.AllClean || result.TrackCount != inventory.TrackCount)
            return 1;
        if (args[0] == "--verify-hosted-inventory")
        {
            var hostedBaseline = AcceptedDeploymentBaselines.HostedInputManifestMigrationCount;
            if (total != hostedBaseline)
            {
                Console.Error.WriteLine(
                    $"Compiled inventory is {total} migration IDs across {inventory.TrackCount} tracks. " +
                    $"The reviewed hosted input manifest baseline remains {hostedBaseline} IDs until directors publish an updated external manifest. " +
                    "No database connection opened.");
                return 1;
            }
        }
        return 0;
    }

    foreach (var name in new[] { "ANDRIL_MIGRATOR_CONNECTION", "PGPASSWORD", "PGSSLPASSWORD" })
        if (Environment.GetEnvironmentVariable(name) is not null)
        {
            Console.Error.WriteLine("Legacy secret environment variable detected. Remove it before running.");
            return 2;
        }

    if (args.Length > 0 && args[0] is "--execute-hosted" or "--execute-hosted-admin-correction")
        return await HostedMigrationGate.ExecuteAsync(args);

    if (args.Length != 5 || args[0] != "--rehearse-local" ||
        !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
        port is < 1 or > 65535 ||
        !Regex.IsMatch(args[2], @"\Aandril_rehearsal_[a-z0-9_]{1,45}\z") ||
        !Regex.IsMatch(args[3], @"\A[a-z_][a-z0-9_]{0,62}\z") ||
        !File.Exists(args[4]) || (Console.IsInputRedirected &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANDRIL_MIGRATOR_PASSFILE"))))
    {
        Console.Error.WriteLine("Invalid invocation. Use offline verification, isolated local rehearsal, or the gated hosted executor.");
        return 2;
    }

    var database = args[2];
    var role = args[3];
    Console.WriteLine($"Local rehearsal target: 127.0.0.1:{port}/{database}; role: {role}");
    Console.Write("Type the exact database name to confirm local rehearsal: ");
    if (!string.Equals(Console.ReadLine(), database, StringComparison.Ordinal))
        return 2;

    var sql = await File.ReadAllTextAsync(args[4]);
    if (string.IsNullOrWhiteSpace(sql))
        return 2;

    var passfile = Environment.GetEnvironmentVariable("ANDRIL_MIGRATOR_PASSFILE");
    if (passfile is not null && (!Path.IsPathFullyQualified(passfile) || !File.Exists(passfile)))
    {
        Console.Error.WriteLine("Invalid local passfile path.");
        return 2;
    }
    if (passfile is null) Console.Write("Local rehearsal password (hidden): ");
    var password = new StringBuilder();
    try
    {
        while (passfile is null)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Escape) return 2;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (password.Length > 0) password.Length--;
            }
            else if (!char.IsControl(key.KeyChar)) password.Append(key.KeyChar);
        }
        Console.WriteLine();
        if (passfile is null && password.Length == 0) return 2;

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = port, Database = database, Username = role,
            SslMode = SslMode.Disable,
            Pooling = false, PersistSecurityInfo = false, IncludeErrorDetail = false,
            LogParameters = false
        };
        if (passfile is null) builder.Password = password.ToString();
        else builder.Passfile = passfile;
        var connectionString = builder.ConnectionString;
        builder.Clear();
        // Refuse an absent database, unexpected identity or elevated role before EF can migrate.
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT current_database() = @database AND current_user::text = @role
                    AND session_user::text = @role AND NOT rolsuper AND NOT rolbypassrls
                    AND NOT rolcreaterole AND NOT rolcreatedb AND NOT rolreplication
                FROM pg_catalog.pg_roles WHERE rolname = current_user
                """, connection);
            command.Parameters.AddWithValue("database", database);
            command.Parameters.AddWithValue("role", role);
            if (await command.ExecuteScalarAsync() is not true)
            {
                Console.Error.WriteLine("Unexpected target identity or elevated migration role. No migration attempted.");
                return 2;
            }
        }
        var summary = await DatabaseDeploymentPlan.DeployAllAsync(connectionString, sql);
        Console.WriteLine($"Migrated tracks: {summary.MigratedTracks}; canonical entitlements installed: {summary.CanonicalEntitlementsInstalled}");
        return summary.MigratedTracks == DatabaseDeploymentPlan.OrderedTracks.Count && summary.CanonicalEntitlementsInstalled ? 0 : 1;
    }
    finally { password.Clear(); }
}
catch (PostgresException ex)
{
    Console.Error.WriteLine($"Database operation failed (SQLSTATE {ex.SqlState}). Stop for review; earlier committed tracks may remain applied.");
    return 1;
}
catch (InvalidOperationException ex) when (ex.Message.Contains("Dedicated login", StringComparison.Ordinal)
                                           || ex.Message.Contains("Effective migration owner", StringComparison.Ordinal))
{
    Console.Error.WriteLine(
        "Hosted deployment identity is incomplete: andril_deployment_migrator cannot SET ROLE to the reviewed track owners.");
    Console.Error.WriteLine(
        "Run reconcile-deployment-migrator-set-privileges.psql as database owner, then verify pg_has_role SET checks before retry.");
    return 1;
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine("Stop for review.");
    return 1;
}
catch (Exception ex)
{
    // Do not print exception details, connection strings or parameters.
    Console.Error.WriteLine($"Runner failed ({ex.GetType().Name}). Stop for review.");
    return 1;
}
