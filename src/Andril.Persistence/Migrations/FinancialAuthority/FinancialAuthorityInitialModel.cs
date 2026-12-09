using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Migrations.FinancialAuthority;

// Frozen migration metadata: later context changes must not alter these targets.
internal static class FinancialAuthorityInitialModel
{
    internal static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("andril_security_authority")
            .HasAnnotation("ProductVersion", "10.0.13")
            .HasAnnotation("Relational:MaxIdentifierLength", 63);
        modelBuilder.UseIdentityByDefaultColumns();
    }
}
