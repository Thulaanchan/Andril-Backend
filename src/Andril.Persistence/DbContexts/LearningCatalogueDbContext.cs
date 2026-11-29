using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.DbContexts;

/// <summary>Learning-owned additive schema, with a separate migration history. Never migrated at startup.</summary>
public sealed class LearningCatalogueDbContext(DbContextOptions<LearningCatalogueDbContext> options) : DbContext(options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.UseNpgsql(x => x.MigrationsHistoryTable("__EFMigrationsHistory_LearningCatalogue", "andril_learning"));
    protected override void OnModelCreating(ModelBuilder b) => Configure(b);
    internal static void Configure(ModelBuilder b)
    {
        b.HasDefaultSchema("andril_learning");
        b.Entity<CataloguePublicationRow>(e =>
        {
            e.ToTable("skill_catalogue_publications"); e.HasKey(x => x.Revision);
            e.Property(x => x.Revision).HasColumnName("revision").ValueGeneratedNever();
            e.Property(x => x.OperationId).HasColumnName("operation_id"); e.HasIndex(x => x.OperationId).IsUnique();
            e.Property(x => x.ApprovalReference).HasColumnName("approval_reference");
        });
        b.Entity<CatalogueCategoryRow>(e =>
        {
            e.ToTable("skill_catalogue_categories"); e.HasKey(x => new { x.Revision, x.Id });
            e.Property(x => x.Revision).HasColumnName("revision"); e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Name).HasColumnName("name");
            e.HasOne<CataloguePublicationRow>().WithMany().HasForeignKey(x => x.Revision).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CatalogueSkillRow>(e =>
        {
            e.ToTable("skill_catalogue_skills"); e.HasKey(x => new { x.Revision, x.Id });
            e.Property(x => x.Revision).HasColumnName("revision"); e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.CategoryId).HasColumnName("category_id"); e.Property(x => x.Name).HasColumnName("name");
            e.Property(x => x.Approved).HasColumnName("approved"); e.Property(x => x.Status).HasColumnName("status");
            e.HasOne<CatalogueCategoryRow>().WithMany().HasForeignKey(x => new { x.Revision, Id = x.CategoryId }).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<CatalogueHeadRow>(e =>
        {
            e.ToTable("skill_catalogue_head"); e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever(); e.Property(x => x.Revision).HasColumnName("revision");
            e.HasOne<CataloguePublicationRow>().WithMany().HasForeignKey(x => x.Revision).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
internal sealed class CataloguePublicationRow { public Guid Revision { get; set; } public Guid OperationId { get; set; } public string ApprovalReference { get; set; } = ""; }
internal sealed class CatalogueCategoryRow { public Guid Revision { get; set; } public Guid Id { get; set; } public string Name { get; set; } = ""; }
internal sealed class CatalogueSkillRow { public Guid Revision { get; set; } public Guid Id { get; set; } public Guid CategoryId { get; set; } public string Name { get; set; } = ""; public bool Approved { get; set; } public int Status { get; set; } }
internal sealed class CatalogueHeadRow { public int Id { get; set; } public Guid? Revision { get; set; } }
