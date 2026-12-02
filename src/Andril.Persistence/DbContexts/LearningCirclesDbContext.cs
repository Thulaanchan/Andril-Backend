using Andril.Learning.Activities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Andril.Persistence.DbContexts;

/// <summary>
/// Learning Circles shared-goal state backed by active Learning Shared Groups.
/// Enforces strict PostgreSQL RLS and Learning eligibility/blocking invariants.
/// </summary>
public sealed class LearningCirclesDbContext(DbContextOptions<LearningCirclesDbContext> options) : DbContext(options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder builder) =>
        builder.UseNpgsql(o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningCircles", "andril_learning"));

    protected override void OnModelCreating(ModelBuilder model) => LearningCirclesModelV1.Configure(model);
}

internal static class LearningCirclesModelV1
{
    internal const string Scope =
        "module='learning' AND kind=6 AND id<>'00000000-0000-0000-0000-000000000000'::uuid AND generation<>'00000000-0000-0000-0000-000000000000'::uuid AND version>0";

    internal const string Members =
        "COALESCE((jsonb_typeof(members)='array' AND jsonb_array_length(members)>=1 AND pair_low IS NULL AND pair_high IS NULL AND content->'Members'=members AND content->>'Id'=id::text AND content->>'Kind'='6'),false)";

    internal static void Configure(ModelBuilder model)
    {
        model.HasDefaultSchema("andril_learning");
        var row = model.Entity<LearningActivityRow>();
        row.ToTable("circle_activities", "andril_learning", t =>
        {
            t.HasCheckConstraint("ck_learning_circle_scope", Scope);
            t.HasCheckConstraint("ck_learning_circle_members", Members);
        });
        row.HasKey(x => x.Id).HasName("pk_learning_circle_activities");
        row.Property(x => x.Id).ValueGeneratedNever();
        row.Property(x => x.Generation).ValueGeneratedNever();
        row.Property(x => x.Module).HasMaxLength(16).IsRequired();
        row.Property(x => x.Kind).HasConversion<int>();
        row.Property(x => x.Status).HasMaxLength(32).IsRequired(false);
        row.Property(x => x.PairLow);
        row.Property(x => x.PairHigh);
        row.Property(x => x.Members).HasColumnType("jsonb").IsRequired();
        row.Property(x => x.Content).HasColumnType("jsonb").IsRequired();
        row.Property(x => x.Version).IsConcurrencyToken();
        foreach (var property in row.Metadata.GetProperties())
        {
            property.SetColumnName(string.Concat(property.Name.Select((c, i) =>
                i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString())));
        }
    }
}

public static class LearningCircleRuntimePermissions
{
    public static string GrantSql(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        using var quoting = new NpgsqlCommandBuilder();
        var name = quoting.QuoteIdentifier(role);
        return $"""
            GRANT USAGE ON SCHEMA andril_learning TO {name};
            GRANT SELECT,INSERT ON andril_learning.circle_activities TO {name};
            GRANT UPDATE(content,members,status,version) ON andril_learning.circle_activities TO {name};
            GRANT EXECUTE ON FUNCTION andril_learning.scope_visible(uuid,text),
                andril_learning.lock_cv_owner(uuid,uuid),
                andril_learning.circle_shared_group_members(uuid,uuid,text,text),
                andril_learning.circle_row_visible(uuid,jsonb,jsonb) TO {name};
            """;
    }
}
