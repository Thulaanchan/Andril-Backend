using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Andril.Persistence.Migrations.FinancialAuthority;

[DbContext(typeof(FinancialAuthorityDbContext))]
public sealed class FinancialAuthorityDbContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) => FinancialAuthorityDbContext.ConfigureModel(modelBuilder);
}
