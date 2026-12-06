using System.Security.Cryptography;
using System.Text.Json;
using Andril.Persistence.Deployment;
using Microsoft.EntityFrameworkCore;

internal static class AcceptedDeploymentInputs
{
    private sealed record Track(int Order, string Name, string[] Ids);
    private sealed record FileDigest(string Path, string Sha256);
    private sealed record Manifest(int Version, Track[] Tracks, FileDigest[] Files);

    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "src", "Andril.Persistence", "Andril.Persistence.csproj")))
                return dir.FullName;
        throw new InvalidOperationException("Deployment source root is unavailable.");
    }

    private static async Task<string> HashAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
    }

    private static async Task<Manifest> CurrentAsync(string sqlPath)
    {
        var root = Root();
        var canonical = Path.GetFullPath(Path.Combine(root, "scripts", "database", "install-canonical-entitlements.sql"));
        if (!string.Equals(Path.GetFullPath(sqlPath), canonical, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Canonical SQL path differs from the reviewed source.");
        var tracks = DatabaseDeploymentPlan.OrderedTracks.Select(track =>
        {
            using var connection = new Npgsql.NpgsqlConnection("Host=127.0.0.1;Database=andril_offline;Username=unused");
            using var db = track.CreateDbContext(connection);
            return new Track(track.Order, track.Name, db.Database.GetMigrations().ToArray());
        }).ToArray();
        var sourceRoots = new[] { "src", "tests", "scripts/database", "tools/Andril.DatabaseMigrator",
            ".github/workflows", "contracts/openapi" };
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".cs", ".csproj", ".props", ".targets", ".sql", ".psql", ".ps1", ".yml", ".yaml", ".json", ".md" };
        var paths = sourceRoots.SelectMany(relative =>
            Directory.EnumerateFiles(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)),
                "*", SearchOption.AllDirectories))
          .Where(path => extensions.Contains(Path.GetExtension(path)))
          .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
              .Any(segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                              segment.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                              segment.Equals("TestResults", StringComparison.OrdinalIgnoreCase)))
          .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
          .OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var files = new List<FileDigest>(paths.Length + 2);
        foreach (var path in paths)
            files.Add(new FileDigest(Path.GetRelativePath(root, path).Replace('\\', '/'), await HashAsync(path)));
        files.Add(new FileDigest("@runner-assembly", await HashAsync(typeof(AcceptedDeploymentInputs).Assembly.Location)));
        files.Add(new FileDigest("@persistence-assembly", await HashAsync(typeof(DatabaseDeploymentPlan).Assembly.Location)));
        return new Manifest(1, tracks, files.ToArray());
    }

    internal static async Task<string> PrintAsync(string sqlPath) =>
        JsonSerializer.Serialize(await CurrentAsync(sqlPath), new JsonSerializerOptions { WriteIndented = true });

    internal static async Task VerifyAsync(string manifestPath, string expectedHash, string sqlPath,
        int requiredMigrationCount)
    {
        if (!Path.IsPathFullyQualified(manifestPath) || !File.Exists(manifestPath) ||
            expectedHash.Length != 64 || expectedHash.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidOperationException("Accepted deployment manifest or digest is missing.");
        var actualHash = await HashAsync(manifestPath);
        if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Accepted deployment manifest digest mismatch.");
        var accepted = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(manifestPath))
            ?? throw new InvalidOperationException("Accepted deployment manifest is invalid.");
        var current = await CurrentAsync(sqlPath);
        if (accepted.Version != 1 || accepted.Tracks is null || accepted.Files is null ||
            accepted.Tracks.Length != 20 || accepted.Tracks.Sum(x => x.Ids.Length) != requiredMigrationCount ||
            JsonSerializer.Serialize(accepted) != JsonSerializer.Serialize(current))
            throw new InvalidOperationException("Deployment inputs, migration IDs, order, or checksums differ from accepted manifest.");
    }
}
