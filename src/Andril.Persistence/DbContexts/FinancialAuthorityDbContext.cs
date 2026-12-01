using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.DbContexts;

// Separate migration chain. Explicit SQL journals are intentionally unmapped,
// like the existing Phase04 finance journals. No startup migration is registered.
public sealed class FinancialAuthorityDbContext(DbContextOptions<FinancialAuthorityDbContext> options) : DbContext(options)
{
    public const string Schema = "andril_security_authority";
    public const string History = "__EFMigrationsHistory_Authority";

    protected override void OnModelCreating(ModelBuilder modelBuilder) => ConfigureModel(modelBuilder);

    internal static void ConfigureModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema)
            .HasAnnotation("ProductVersion", "10.0.13")
            .HasAnnotation("Relational:MaxIdentifierLength", 63);
        modelBuilder.UseIdentityByDefaultColumns();
    }
}
