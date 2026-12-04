using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.DbContexts;

/// <summary>
/// Isolated additive runtime migration context for Workstream E Social extensions
/// (explicit eligibility projection, FORCE RLS abuse reporting, and contextual AI actor reader).
/// Preserves M2's SocialDbContext migration history and snapshot unchanged.
/// </summary>
public sealed class SocialRuntimeDbContext(DbContextOptions<SocialRuntimeDbContext> options) : DbContext(options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder builder) =>
        builder.UseNpgsql(o => o.MigrationsHistoryTable("__EFMigrationsHistory_SocialRuntime", "andril_social"));

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");
}
