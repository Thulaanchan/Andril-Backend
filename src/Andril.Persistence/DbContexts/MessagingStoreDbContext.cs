using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.DbContexts;

/// <summary>
/// Runtime PostgreSQL messaging store migration & transaction context for `andril_chat`
/// (`B03-T26`), intentionally keeping `ChatDbContext` untouched for M6 model isolation tests.
/// </summary>
public sealed class MessagingStoreDbContext(DbContextOptions<MessagingStoreDbContext> options) : DbContext(options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder builder) =>
        builder.UseNpgsql(o => o.MigrationsHistoryTable("__EFMigrationsHistory_Messaging", "andril_chat"));

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_chat");
}
