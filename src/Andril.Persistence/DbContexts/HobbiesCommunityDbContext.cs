using Andril.Hobbies.Connections;
using Andril.Hobbies.Preferences;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Andril.Persistence.DbContexts;

/// <summary>
/// Hobbies Preferences and People Connections persistence context.
/// Zero Event entities or tables. Enforces FORCE RLS in PostgreSQL.
/// </summary>
public sealed class HobbiesCommunityDbContext(DbContextOptions<HobbiesCommunityDbContext> options) : DbContext(options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder builder) =>
        builder.UseNpgsql(o => o.MigrationsHistoryTable("__EFMigrationsHistory_HobbiesCommunity", "andril_hobbies"));

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        HobbiesCommunityModelV1.Configure(modelBuilder);

    public DbSet<HobbiesPreferences> HobbyPreferences => Set<HobbiesPreferences>();
    public DbSet<HobbiesConnection> HobbyConnections => Set<HobbiesConnection>();
}

internal static class HobbiesCommunityModelV1
{
    internal static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("andril_hobbies");

        modelBuilder.Entity<HobbiesPreferences>(entity =>
        {
            entity.ToTable("hobby_preferences", "andril_hobbies", table =>
            {
                table.HasCheckConstraint("ck_hobby_preferences_profile", "owner_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid");
                table.HasCheckConstraint("ck_hobby_preferences_interests_json", "jsonb_typeof(interests_json) = 'array'");
                table.HasCheckConstraint("ck_hobby_preferences_revision", "revision > 0");
            });
            entity.HasKey(x => x.OwnerProfileId).HasName("pk_hobby_preferences");
            entity.Property(x => x.OwnerProfileId).HasColumnName("owner_profile_id").ValueGeneratedNever();
            entity.Property(x => x.InterestsJson).HasColumnName("interests_json").HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.ActivityStyle).HasColumnName("activity_style").HasMaxLength(100);
            entity.Property(x => x.IsDiscoverableForConnections).HasColumnName("is_discoverable_for_connections");
            entity.Property(x => x.Revision).HasColumnName("revision").IsConcurrencyToken();
            entity.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc").HasColumnType("timestamp with time zone");
        });

        modelBuilder.Entity<HobbiesConnection>(entity =>
        {
            entity.ToTable("hobby_connections", "andril_hobbies", table =>
            {
                table.HasCheckConstraint("ck_hobby_connections_ids",
                    "id <> '00000000-0000-0000-0000-000000000000'::uuid AND requester_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid AND recipient_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid AND requester_profile_id <> recipient_profile_id");
                table.HasCheckConstraint("ck_hobby_connections_pair", "pair_low IS NOT NULL AND pair_high IS NOT NULL AND pair_low < pair_high");
                table.HasCheckConstraint("ck_hobby_connections_status", "status IN (1, 2, 3, 4, 5)");
                table.HasCheckConstraint("ck_hobby_connections_revision", "revision > 0");
            });
            entity.HasKey(x => x.Id).HasName("pk_hobby_connections");
            entity.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(x => x.RequesterProfileId).HasColumnName("requester_profile_id");
            entity.Property(x => x.RecipientProfileId).HasColumnName("recipient_profile_id");
            entity.Property(x => x.PairLow).HasColumnName("pair_low");
            entity.Property(x => x.PairHigh).HasColumnName("pair_high");
            entity.Property(x => x.Status).HasColumnName("status").HasConversion<int>();
            entity.Property(x => x.Revision).HasColumnName("revision").IsConcurrencyToken();
            entity.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc").HasColumnType("timestamp with time zone");
            entity.Property(x => x.UpdatedAtUtc).HasColumnName("updated_at_utc").HasColumnType("timestamp with time zone");
            entity.HasIndex(x => new { x.PairLow, x.PairHigh })
                .IsUnique()
                .HasFilter("status IN (1, 2)")
                .HasDatabaseName("ux_hobby_connections_live_pair");
        });
    }
}

public static class HobbiesCommunityRuntimePermissions
{
    public static string GrantSql(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        using var quoting = new NpgsqlCommandBuilder();
        var name = quoting.QuoteIdentifier(role);
        return $"""
            GRANT USAGE ON SCHEMA andril_hobbies TO {name};
            GRANT SELECT, INSERT, UPDATE ON andril_hobbies.hobby_preferences TO {name};
            GRANT SELECT, INSERT, UPDATE ON andril_hobbies.hobby_connections TO {name};
            GRANT EXECUTE ON FUNCTION andril_hobbies.discover_hobby_people(uuid, text, integer),
                andril_hobbies.hobby_pair_blocked(uuid, uuid) TO {name};
            """;
    }
}
