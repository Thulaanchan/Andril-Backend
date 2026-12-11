using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography.X509Certificates;
using System.Security.AccessControl;
using System.Security.Principal;
using Andril.Persistence.Deployment;
using Npgsql;

internal static class HostedMigrationGate
{
    private const string Host = "aws-1-ap-southeast-2.pooler.supabase.com";
    private const string ProjectReference = "natnqhjuxvjizgkaqlhp";
    private const string ExecutionGate = "andril-dev/natnqhjuxvjizgkaqlhp/postgres";

    internal static async Task<int> ExecuteAsync(string[] args)
    {
        var adminCorrection = args[0] == "--execute-hosted-admin-correction";
        var expectedRole = adminCorrection ? "andril_accounts_migrator" : "andril_deployment_migrator";
        if (args.Length != 7 || args[1] != Host || args[2] != "5432" ||
            args[3] != "postgres" ||
            args[4] != expectedRole + "." + ProjectReference ||
            !Path.IsPathFullyQualified(args[5]) || !File.Exists(args[5]) ||
            !Path.IsPathFullyQualified(args[6]) || !File.Exists(args[6]) ||
            Console.IsInputRedirected ||
            Environment.GetEnvironmentVariable("ANDRIL_HOSTED_MIGRATION_EXECUTION_GATE") != ExecutionGate ||
            Environment.GetEnvironmentVariable("ANDRIL_B04_MAINTENANCE_CONFIRMED") != "andril-dev/writes-paused")
        {
            Console.Error.WriteLine("Hosted target or execution gate is invalid. No migration attempted.");
            return 2;
        }

        var manifestPath = Environment.GetEnvironmentVariable("ANDRIL_HOSTED_MIGRATION_BACKUP_MANIFEST");
        if (string.IsNullOrWhiteSpace(manifestPath) ||
            !Path.IsPathFullyQualified(manifestPath) || !File.Exists(manifestPath))
        {
            Console.Error.WriteLine("Verified backup manifest is required.");
            return 2;
        }
        RejectSyncedOrRepositoryPath(manifestPath);
        var acceptedInputs = Environment.GetEnvironmentVariable("ANDRIL_ACCEPTED_INPUT_MANIFEST");
        var acceptedDigest = Environment.GetEnvironmentVariable("ANDRIL_ACCEPTED_INPUT_MANIFEST_SHA256");
        if (string.IsNullOrWhiteSpace(acceptedInputs) || string.IsNullOrWhiteSpace(acceptedDigest))
            throw new InvalidOperationException("Accepted deployment input manifest is required.");
        RejectSyncedOrRepositoryPath(acceptedInputs);
        await AcceptedDeploymentInputs.VerifyAsync(acceptedInputs, acceptedDigest, args[6],
            adminCorrection
                ? AcceptedDeploymentBaselines.HostedAdminCorrectionInputMigrationCount
                : AcceptedDeploymentBaselines.HostedInputManifestMigrationCount);
        using var ca = X509CertificateLoader.LoadCertificateFromFile(args[5]);
        if (!ca.Extensions.OfType<X509BasicConstraintsExtension>().Any(x => x.CertificateAuthority))
        {
            Console.Error.WriteLine("Approved CA file is not a CA certificate.");
            return 2;
        }
        var limitedRecovery = await VerifyBackupAsync(manifestPath);
        if (adminCorrection)
        {
            using var backup = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
            var maintenance = Environment.GetEnvironmentVariable("ANDRIL_B04_MAINTENANCE_STARTED_UTC");
            if (limitedRecovery || !DateTimeOffset.TryParse(maintenance, out var startedAt) ||
                backup.RootElement.GetProperty("created_utc").GetDateTimeOffset() < startedAt ||
                backup.RootElement.GetProperty("migration_tracks_inventory").GetInt32() != 20 ||
                backup.RootElement.GetProperty("migration_history_rows").GetInt32() != AdminGrantCorrectionDeployment.ReviewedMigrationCount - 1)
                throw new InvalidOperationException("The Admin correction requires a full backup of the accepted pre-correction database in the maintenance window.");
        }
        string? passfile = null;
        if (!limitedRecovery)
        {
            passfile = Environment.GetEnvironmentVariable("ANDRIL_MIGRATOR_PASSFILE");
            if (string.IsNullOrWhiteSpace(passfile) || !Path.IsPathFullyQualified(passfile) || !File.Exists(passfile))
                throw new InvalidOperationException("Protected full-backup credential file is required.");
            RejectSyncedOrRepositoryPath(passfile);
            EnsureProtectedPassfile(passfile);
        }

        var offline = DatabaseDeploymentPlan.VerifyAllTracksOffline();
        if (!offline.AllClean || offline.TrackCount != 20)
        {
            Console.Error.WriteLine("Offline migration inventory failed. No migration attempted.");
            return 2;
        }
        var sql = await File.ReadAllTextAsync(args[6]);
        if (string.IsNullOrWhiteSpace(sql)) return 2;

        var role = args[4].Split('.')[0];
        var exactTarget = $"{Host}:5432/postgres/{args[4]}";
        Console.WriteLine($"Hosted migration target: {exactTarget}");
        Console.Write("Type the exact hosted target to authorize execution: ");
        if (!string.Equals(Console.ReadLine(), exactTarget, StringComparison.Ordinal)) return 2;

        var password = string.Empty;
        if (limitedRecovery)
        {
            Console.Write("Hosted migrator password (hidden): ");
            password = ReadPassword();
            if (password.Length == 0) return 2;
        }

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = Host, Port = 5432, Database = "postgres", Username = args[4],
            SslMode = SslMode.VerifyFull, RootCertificate = Path.GetFullPath(args[5]),
            Pooling = false,
            PersistSecurityInfo = false, IncludeErrorDetail = false, LogParameters = false,
            Timeout = 15, CommandTimeout = 60
        };
        if (limitedRecovery) builder.Password = password;
        else builder.Passfile = Path.GetFullPath(passfile!);
        var connectionString = builder.ConnectionString;
        builder.Clear();
        password = string.Empty;
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT current_database() = 'postgres' AND current_user::text = @role
                    AND session_user::text = @role AND ssl.ssl
                    AND NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcreaterole
                    AND NOT r.rolcreatedb AND NOT r.rolreplication AND NOT r.rolinherit
                FROM pg_catalog.pg_roles r
                JOIN pg_catalog.pg_stat_ssl ssl ON ssl.pid = pg_backend_pid()
                WHERE r.rolname = current_user
                """, connection);
            command.Parameters.AddWithValue("role", role);
            if (await command.ExecuteScalarAsync() is not true)
            {
                Console.Error.WriteLine("Hosted identity, TLS, or restricted-role preflight failed. No migration attempted.");
                return 2;
            }
        }

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync();
        await using var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_lock(5639734629949361234)", lockConnection);
        if (await lockCommand.ExecuteScalarAsync() is not true)
        {
            Console.Error.WriteLine("Another ANDRIL deployment holds the migration lock. No migration attempted.");
            return 2;
        }
        try
        {
            if (adminCorrection)
            {
                await AdminGrantCorrectionDeployment.ApplyAsync(lockConnection);
                Console.WriteLine("Applied and verified only the Accounts Admin grant owner-scope migration.");
                return 0;
            }
            await DatabaseDeploymentPlan.VerifyAppliedMigrationPrefixesAsync(connectionString);
            var summary = await DatabaseDeploymentPlan.DeployAllAsync(connectionString, sql);
            Console.WriteLine($"Migrated tracks: {summary.MigratedTracks}; canonical entitlements installed: {summary.CanonicalEntitlementsInstalled}");
            return summary.MigratedTracks == 20 && summary.CanonicalEntitlementsInstalled ? 0 : 1;
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(5639734629949361234)", lockConnection);
            await unlock.ExecuteScalarAsync();
        }
    }

    private static string ReadPassword()
    {
        var chars = new List<char>();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); break; }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (chars.Count > 0) chars.RemoveAt(chars.Count - 1);
                continue;
            }
            if (!char.IsControl(key.KeyChar)) chars.Add(key.KeyChar);
        }
        var value = new string(chars.ToArray());
        chars.Clear();
        return value;
    }

    private static void RejectSyncedOrRepositoryPath(string path)
    {
        var full = Path.GetFullPath(path);
        var segments = full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(x => x.Equals("OneDrive", StringComparison.OrdinalIgnoreCase) ||
                              x.Equals("Develop", StringComparison.OrdinalIgnoreCase) ||
                              x.Equals("Dropbox", StringComparison.OrdinalIgnoreCase) ||
                              x.Equals("Google Drive", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Credential or backup evidence path is inside a repository or synchronized folder.");
    }

    private static void EnsureProtectedPassfile(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("Hosted passfile ACL verification requires Windows.");
        var file = new FileInfo(path);
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Passfile cannot be a reparse point.");
        var current = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Windows identity is unavailable.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var acl = file.GetAccessControl();
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow &&
                rule.FileSystemRights.HasFlag(FileSystemRights.ReadData) &&
                rule.IdentityReference is SecurityIdentifier sid &&
                !sid.Equals(current) && !sid.Equals(system) && !sid.Equals(administrators))
                throw new InvalidOperationException("Passfile ACL permits another principal to read it.");
        }
    }

    internal static async Task<bool> VerifyBackupAsync(string manifestPath)
    {
        if (!manifestPath.EndsWith(".pgdump.manifest.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Backup manifest name is invalid.");
        var archive = manifestPath[..^".manifest.json".Length];
        if (!File.Exists(archive)) throw new InvalidOperationException("Backup archive is missing.");
        RejectSyncedOrRepositoryPath(archive);
        await using var stream = File.OpenRead(manifestPath);
        using var manifest = await JsonDocument.ParseAsync(stream);
        var root = manifest.RootElement;
        var limited = root.TryGetProperty("scope", out var scope);
        if (limited)
        {
            if (scope.GetString() != "andril_identity only" ||
                root.GetProperty("source").GetString() != "andril-dev" ||
                string.IsNullOrWhiteSpace(root.GetProperty("classified_snapshot").GetString()) ||
                root.GetProperty("archive_bytes").GetInt64() != new FileInfo(archive).Length ||
                root.GetProperty("applied_ids").GetArrayLength() != 8)
                throw new InvalidOperationException("Limited recovery scope or classification evidence is invalid.");
            var approvedHash = Environment.GetEnvironmentVariable("ANDRIL_APPROVED_RECOVERY_ARCHIVE_SHA256");
            if (string.IsNullOrWhiteSpace(approvedHash) ||
                !string.Equals(root.GetProperty("archive_sha256").GetString(), approvedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Limited recovery archive hash is not independently pinned.");
            var maintenance = Environment.GetEnvironmentVariable("ANDRIL_B04_MAINTENANCE_STARTED_UTC");
            if (!DateTimeOffset.TryParse(maintenance, out var maintenanceStart) ||
                root.GetProperty("created_utc").GetDateTimeOffset() < maintenanceStart)
                throw new InvalidOperationException("Limited recovery archive predates the confirmed maintenance window.");
            var excluded = root.GetProperty("excluded").EnumerateArray()
                .Select(x => x.GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!new[] { "Supabase Auth", "sessions", "refresh tokens", "Supabase Storage", "complete login recovery" }
                .All(excluded.Contains))
                throw new InvalidOperationException("Limited recovery exclusions are incomplete.");
            var securityPath = archive + ".security-catalog.tsv";
            var resultPath = archive + ".recovery-result.json";
            var tocPath = archive + ".toc.txt";
            if (!File.Exists(securityPath) || !File.Exists(resultPath) || !File.Exists(tocPath))
                throw new InvalidOperationException("Limited recovery sidecars are missing.");
            await using (var securityStream = File.OpenRead(securityPath))
            {
                var securityHash = Convert.ToHexString(await SHA256.HashDataAsync(securityStream)).ToLowerInvariant();
                if (securityHash != root.GetProperty("security_catalog_sha256").GetString())
                    throw new InvalidOperationException("Limited recovery security sidecar differs.");
            }
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            var verdict = result.RootElement;
            // Historical restore evidence records its original machine path. On a
            // relocated machine, bind it by archive name plus the pinned SHA-256.
            if (!string.Equals(Path.GetFileName(verdict.GetProperty("archive").GetString() ?? ""),
                    Path.GetFileName(archive), StringComparison.OrdinalIgnoreCase) ||
                verdict.GetProperty("sha256").GetString() != approvedHash ||
                verdict.GetProperty("table_counts").GetString() != "8/8 matched" ||
                verdict.GetProperty("migration_ids").GetString() != "8/8 matched" ||
                verdict.GetProperty("application_security_catalog").GetString() != "matched" ||
                verdict.GetProperty("full_supabase_recovery").GetBoolean())
                throw new InvalidOperationException("Limited recovery restore evidence is incomplete.");
            var toc = await File.ReadAllTextAsync(tocPath);
            if (Regex.IsMatch(toc, @"(?m)^\d+;.*\s(auth|storage|vault|realtime)\s") ||
                Regex.Matches(toc, @"(?m)^\d+;.*\bTABLE DATA andril_identity\s").Count != 8 ||
                !toc.Contains("TABLE DATA andril_identity __EFMigrationsHistory", StringComparison.Ordinal))
                throw new InvalidOperationException("Limited recovery TOC scope differs.");
            using var inspect = new Process();
            inspect.StartInfo.FileName = "pg_restore";
            inspect.StartInfo.ArgumentList.Add("--list");
            inspect.StartInfo.ArgumentList.Add(archive);
            inspect.StartInfo.UseShellExecute = false;
            inspect.StartInfo.RedirectStandardOutput = true;
            inspect.StartInfo.RedirectStandardError = true;
            inspect.Start();
            var tocRead = inspect.StandardOutput.ReadToEndAsync();
            var errorRead = inspect.StandardError.ReadToEndAsync();
            using var inspectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await inspect.WaitForExitAsync(inspectTimeout.Token); }
            catch (OperationCanceledException)
            {
                inspect.Kill(entireProcessTree: true);
                throw new InvalidOperationException("Archive TOC inspection timed out.");
            }
            var archiveToc = await tocRead;
            _ = await errorRead;
            if (inspect.ExitCode != 0 ||
                Regex.IsMatch(archiveToc, @"(?m)^\d+;.*\s(auth|storage|vault|realtime)\s") ||
                Regex.Matches(archiveToc, @"(?m)^\d+;.*\bTABLE DATA andril_identity\s").Count != 8 ||
                !archiveToc.Contains("TABLE DATA andril_identity __EFMigrationsHistory", StringComparison.Ordinal))
                throw new InvalidOperationException("Actual archive TOC scope differs.");
        }
        else if (root.GetProperty("endpoint_host").GetString() != Host ||
                 root.GetProperty("database").GetString() != "postgres" ||
                 root.GetProperty("postgresql_client_major").GetInt32() != 17 ||
                 root.GetProperty("archive_format").GetString() != "PostgreSQL custom (-Fc), unfiltered database dump" ||
                 root.GetProperty("credentials_in_manifest").GetBoolean())
            throw new InvalidOperationException("Backup manifest target or format is invalid.");
        var expected = root.GetProperty("archive_sha256").GetString();
        if (expected is null || !Regex.IsMatch(expected, @"\A[a-f0-9]{64}\z"))
            throw new InvalidOperationException("Backup checksum is invalid.");
        await using var archiveStream = File.OpenRead(archive);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(archiveStream)).ToLowerInvariant();
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new InvalidOperationException("Backup checksum mismatch.");
        return limited;
    }
}
