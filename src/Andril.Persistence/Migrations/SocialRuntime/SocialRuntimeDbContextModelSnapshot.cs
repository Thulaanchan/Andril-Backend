using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

[DbContext(typeof(SocialRuntimeDbContext))]
internal sealed class SocialRuntimeDbContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");
}
