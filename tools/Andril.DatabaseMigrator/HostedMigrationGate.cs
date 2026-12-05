using System.Security.Cryptography;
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
        if (args.Length != 7 || args[1] != Host || args[2] != "5432" ||
            args[3] != "postgres" ||
            !Regex.IsMatch(args[4], @"\A[a-z_][a-z0-9_]{0,62}\." + ProjectReference + @"\z") ||
            !Path.IsPathFullyQualified(args[5]) || !File.Exists(args[5]) ||
            !Path.IsPathFullyQualified(args[6]) || !File.Exists(args[6]) ||
            Console.IsInputRedirected ||
            Environment.GetEnvironmentVariable("ANDRIL_HOSTED_MIGRATION_EXECUTION_GATE") != ExecutionGate)
        {
            Console.Error.WriteLine("Hosted target or execution gate is invalid. No migration attempted.");
            return 2;
        }

        var passfile = Environment.GetEnvironmentVariable("ANDRIL_MIGRATOR_PASSFILE");
        var manifestPath = Environment.GetEnvironmentVariable("ANDRIL_HOSTED_MIGRATION_BACKUP_MANIFEST");
        if (string.IsNullOrWhiteSpace(passfile) || !Path.IsPathFullyQualified(passfile) ||
            !File.Exists(passfile) || string.IsNullOrWhiteSpace(manifestPath) ||
            !Path.IsPathFullyQualified(manifestPath) || !File.Exists(manifestPath))
        {
            Console.Error.WriteLine("Protected passfile and verified backup manifest are required.");
            return 2;
        }
        RejectSyncedOrRepositoryPath(passfile);
        RejectSyncedOrRepositoryPath(manifestPath);
        EnsureProtectedPassfile(passfile);
        var acceptedInputs = Environment.GetEnvironmentVariable("ANDRIL_ACCEPTED_INPUT_MANIFEST");
        var acceptedDigest = Environment.GetEnvironmentVariable("ANDRIL_ACCEPTED_INPUT_MANIFEST_SHA256");
        if (string.IsNullOrWhiteSpace(acceptedInputs) || string.IsNullOrWhiteSpace(acceptedDigest))
            throw new InvalidOperationException("Accepted deployment input manifest is required.");
        RejectSyncedOrRepositoryPath(acceptedInputs);
        await AcceptedDeploymentInputs.VerifyAsync(acceptedInputs, acceptedDigest, args[6], 96);
        using var ca = X509CertificateLoader.LoadCertificateFromFile(args[5]);
        if (!ca.Extensions.OfType<X509BasicConstraintsExtension>().Any(x => x.CertificateAuthority))
        {
            Console.Error.WriteLine("Approved CA file is not a CA certificate.");
            return 2;
        }
        await VerifyBackupAsync(manifestPath);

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

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = Host, Port = 5432, Database = "postgres", Username = args[4],
            SslMode = SslMode.VerifyFull, RootCertificate = Path.GetFullPath(args[5]),
            Passfile = Path.GetFullPath(passfile), Pooling = false,
            PersistSecurityInfo = false, IncludeErrorDetail = false, LogParameters = false,
            Timeout = 15, CommandTimeout = 60
        };
        var connectionString = builder.ConnectionString;
        builder.Clear();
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

        await DatabaseDeploymentPlan.VerifyAppliedMigrationPrefixesAsync(connectionString);
        var summary = await DatabaseDeploymentPlan.DeployAllAsync(connectionString, sql);
        Console.WriteLine($"Migrated tracks: {summary.MigratedTracks}; canonical entitlements installed: {summary.CanonicalEntitlementsInstalled}");
        return summary.MigratedTracks == 20 && summary.CanonicalEntitlementsInstalled ? 0 : 1;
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

    private static async Task VerifyBackupAsync(string manifestPath)
    {
        if (!manifestPath.EndsWith(".pgdump.manifest.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Backup manifest name is invalid.");
        var archive = manifestPath[..^".manifest.json".Length];
        if (!File.Exists(archive)) throw new InvalidOperationException("Backup archive is missing.");
        RejectSyncedOrRepositoryPath(archive);
        await using var stream = File.OpenRead(manifestPath);
        using var manifest = await JsonDocument.ParseAsync(stream);
        var root = manifest.RootElement;
        if (root.GetProperty("endpoint_host").GetString() != Host ||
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
    }
}
