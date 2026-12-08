using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Andril.Persistence.Deployment;

public static class AdminGrantCorrectionDeployment
{
    public const string MigrationId = "20261208090000_AdminGrantOwnerScopes";
    public const int ReviewedMigrationCount = 99;

    // Caller holds the existing hosted deployment lock and passes a verified
    // Accounts migration-owner connection. This executes only the named delta.
    public static async Task ApplyAsync(NpgsqlConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var accounts = DatabaseDeploymentPlan.OrderedTracks.Single(track => track.Name == "Accounts");
        await using var context = accounts.CreateDbContext(connection);
        var source = context.Database.GetMigrations().Order(StringComparer.Ordinal).ToArray();
        var applied = (await context.Database.GetAppliedMigrationsAsync(cancellationToken))
            .Order(StringComparer.Ordinal).ToArray();
        if (source.LastOrDefault() != MigrationId || applied.Length != source.Length - 1 ||
            !applied.SequenceEqual(source.Take(source.Length - 1), StringComparer.Ordinal))
            throw new InvalidOperationException("Accounts history must contain exactly the accepted prefix before the Admin correction.");
        await context.GetService<IMigrator>().MigrateAsync(MigrationId, cancellationToken);
        var verified = (await context.Database.GetAppliedMigrationsAsync(cancellationToken))
            .Order(StringComparer.Ordinal);
        if (!verified.SequenceEqual(source, StringComparer.Ordinal))
            throw new InvalidOperationException("The resulting Accounts migration history differs from the reviewed manifest.");
    }
}
