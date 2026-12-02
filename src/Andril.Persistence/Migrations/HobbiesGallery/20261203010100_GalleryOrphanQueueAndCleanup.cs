using System;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Andril.Persistence.Migrations.HobbiesGallery;

/// <summary>
/// Durable Hobbies Gallery orphan storage queue (<c>B05-T07</c>) keeping failed deletions and
/// replaced private objects cleanly tracked under <c>FORCE ROW LEVEL SECURITY</c> and
/// <c>SECURITY DEFINER</c> helpers while preserving <see cref="HobbiesGalleryDbContext"/> model parity.
/// </summary>
[DbContext(typeof(HobbiesGalleryDbContext))]
[Migration("20261203010100_GalleryOrphanQueueAndCleanup")]
public partial class GalleryOrphanQueueAndCleanup : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
#pragma warning disable 612, 618
        modelBuilder
            .HasAnnotation("ProductVersion", "10.0.13")
            .HasAnnotation("Relational:MaxIdentifierLength", 63);

        NpgsqlModelBuilderExtensions.UseIdentityByDefaultColumns(modelBuilder);

        modelBuilder.Entity("Andril.Hobbies.Entities.GalleryMedia", b =>
        {
            b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("uuid");
            b.Property<string>("Category").IsRequired().HasColumnType("text");
            b.Property<DateTimeOffset>("CreatedAtUtc").HasColumnType("timestamp with time zone");
            b.Property<string>("Description").HasColumnType("text");
            b.Property<bool>("IsDeleted").HasColumnType("boolean");
            b.Property<bool>("IsPrivate").HasColumnType("boolean");
            b.Property<string>("MediaType").IsRequired().HasColumnType("text");
            b.Property<string>("Module").IsRequired().HasColumnType("text");
            b.Property<Guid>("OwnerModuleProfileId").HasColumnType("uuid");
            b.Property<string>("ProviderGeneration").HasColumnType("text");
            b.Property<string>("StorageObjectKey").IsRequired().HasColumnType("text");
            b.Property<string>("Title").IsRequired().HasColumnType("text");
            b.HasKey("Id");
            b.HasIndex("OwnerModuleProfileId", "Module", "IsDeleted", "CreatedAtUtc");
            b.ToTable("GalleryMedia", "andril_hobbies");
        });

        modelBuilder.Entity("Andril.Hobbies.Entities.GalleryPreferences", b =>
        {
            b.Property<Guid>("OwnerModuleProfileId").HasColumnType("uuid");
            b.Property<Guid?>("CoverMediaId").HasColumnType("uuid");
            b.HasKey("OwnerModuleProfileId");
            b.ToTable("GalleryPreferences", "andril_hobbies");
        });

        modelBuilder.Entity("Andril.Persistence.Configurations.GalleryUploadOperation", b =>
        {
            b.Property<Guid>("OwnerId").HasColumnType("uuid").HasColumnName("owner_module_profile_id");
            b.Property<string>("Module").IsRequired().HasColumnType("text").HasColumnName("module");
            b.Property<short>("Kind").HasColumnType("smallint").HasColumnName("operation_kind");
            b.Property<Guid>("OperationId").HasColumnType("uuid").HasColumnName("operation_id");
            b.Property<DateTimeOffset>("CreatedAtUtc").HasColumnType("timestamp with time zone").HasColumnName("created_at_utc");
            b.Property<string>("Fingerprint").IsRequired().HasColumnType("character(64)").HasColumnName("fingerprint_sha256").IsFixedLength();
            b.Property<Guid>("MediaId").HasColumnType("uuid").HasColumnName("media_id");
            b.Property<string>("PrivateObjectKey").IsRequired().HasColumnType("text").HasColumnName("private_object_key");
            b.Property<string>("ProviderGeneration").HasColumnType("text").HasColumnName("provider_generation");
            b.Property<long>("Revision").IsConcurrencyToken().HasColumnType("bigint").HasColumnName("revision");
            b.Property<short>("State").HasColumnType("smallint").HasColumnName("state");
            b.Property<DateTimeOffset>("UpdatedAtUtc").HasColumnType("timestamp with time zone").HasColumnName("updated_at_utc");
            b.HasKey("OwnerId", "Module", "Kind", "OperationId");
            b.HasIndex("MediaId").IsUnique();
            b.HasIndex("PrivateObjectKey").IsUnique();
            b.ToTable("GalleryUploadOperations", "andril_hobbies", t =>
            {
                t.HasCheckConstraint("CK_GalleryUploadOperations_evidence", "fingerprint_sha256 ~ '^[0-9A-F]{64}$' AND private_object_key ~ '[^[:space:]]' AND ((state = 0 AND provider_generation IS NULL) OR (state IN (1, 2) AND provider_generation IS NOT NULL AND provider_generation ~ '[^[:space:]]'))");
                t.HasCheckConstraint("CK_GalleryUploadOperations_revision", "revision = state AND updated_at_utc >= created_at_utc");
                t.HasCheckConstraint("CK_GalleryUploadOperations_scope", "module = 'Hobbies' AND operation_kind = 0 AND owner_module_profile_id <> '00000000-0000-0000-0000-000000000000' AND operation_id <> '00000000-0000-0000-0000-000000000000' AND media_id <> '00000000-0000-0000-0000-000000000000'");
            });
        });
#pragma warning restore 612, 618
    }

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE andril_hobbies.gallery_orphan_queue (
                id uuid PRIMARY KEY CHECK (id <> '00000000-0000-0000-0000-000000000000'::uuid),
                owner_module_profile_id uuid NOT NULL CHECK (owner_module_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                media_id uuid NOT NULL CHECK (media_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                storage_object_key text NOT NULL CHECK (btrim(storage_object_key) <> ''),
                reason character varying(64) NOT NULL CHECK (reason IN ('deleted_media', 'replaced_media', 'abandoned_upload')),
                attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
                next_attempt_at_utc timestamptz NOT NULL CHECK (isfinite(next_attempt_at_utc)),
                created_at_utc timestamptz NOT NULL CHECK (isfinite(created_at_utc)),
                last_claim_id uuid NULL,
                cleaned_at_utc timestamptz NULL CHECK (cleaned_at_utc IS NULL OR isfinite(cleaned_at_utc))
            );

            CREATE UNIQUE INDEX ux_gallery_orphan_active_key
                ON andril_hobbies.gallery_orphan_queue(storage_object_key)
                WHERE cleaned_at_utc IS NULL;

            CREATE INDEX ix_gallery_orphan_due
                ON andril_hobbies.gallery_orphan_queue(next_attempt_at_utc, id)
                WHERE cleaned_at_utc IS NULL;

            REVOKE ALL ON andril_hobbies.gallery_orphan_queue FROM PUBLIC;
            ALTER TABLE andril_hobbies.gallery_orphan_queue ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.gallery_orphan_queue FORCE ROW LEVEL SECURITY;
            CREATE POLICY gallery_orphan_queue_owner ON andril_hobbies.gallery_orphan_queue
                TO CURRENT_USER USING (true) WITH CHECK (true);

            CREATE FUNCTION andril_hobbies.enqueue_gallery_orphan(
                p_owner_profile_id uuid,
                p_media_id uuid,
                p_storage_object_key text,
                p_reason varchar,
                p_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF p_owner_profile_id IS NULL OR p_owner_profile_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR p_media_id IS NULL OR p_media_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR p_storage_object_key IS NULL OR btrim(p_storage_object_key) = ''
                   OR p_reason NOT IN ('deleted_media', 'replaced_media', 'abandoned_upload')
                   OR p_now IS NULL OR NOT isfinite(p_now) THEN
                    RETURN false;
                END IF;

                INSERT INTO andril_hobbies.gallery_orphan_queue(
                    id, owner_module_profile_id, media_id, storage_object_key, reason,
                    attempt_count, next_attempt_at_utc, created_at_utc)
                VALUES (
                    md5(p_owner_profile_id::text || '|' || p_media_id::text || '|' || btrim(p_storage_object_key))::uuid,
                    p_owner_profile_id, p_media_id, btrim(p_storage_object_key), p_reason,
                    0, p_now, p_now)
                ON CONFLICT (storage_object_key) WHERE cleaned_at_utc IS NULL DO NOTHING;

                RETURN true;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_hobbies.enqueue_gallery_orphan(uuid,uuid,text,varchar,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_hobbies.claim_due_gallery_orphans(
                p_max_candidates integer,
                p_claim_id uuid,
                p_now timestamptz)
            RETURNS TABLE(id uuid, storage_object_key text)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF p_max_candidates IS NULL OR p_max_candidates < 1
                   OR p_claim_id IS NULL OR p_now IS NULL OR NOT isfinite(p_now) THEN
                    RETURN;
                END IF;

                RETURN QUERY
                WITH due AS (
                    SELECT q.id
                    FROM andril_hobbies.gallery_orphan_queue q
                    WHERE q.cleaned_at_utc IS NULL
                      AND q.next_attempt_at_utc <= p_now
                    ORDER BY q.next_attempt_at_utc, q.id
                    LIMIT LEAST(p_max_candidates, 100)
                    FOR UPDATE SKIP LOCKED
                )
                UPDATE andril_hobbies.gallery_orphan_queue q
                   SET last_claim_id = p_claim_id,
                       attempt_count = q.attempt_count + 1,
                       next_attempt_at_utc = p_now + interval '5 minutes'
                  FROM due
                 WHERE q.id = due.id
                RETURNING q.id, q.storage_object_key;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_hobbies.claim_due_gallery_orphans(integer,uuid,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_hobbies.complete_gallery_orphan(
                p_id uuid,
                p_claim_id uuid,
                p_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF p_id IS NULL OR p_claim_id IS NULL OR p_now IS NULL OR NOT isfinite(p_now) THEN
                    RETURN false;
                END IF;

                UPDATE andril_hobbies.gallery_orphan_queue
                   SET cleaned_at_utc = p_now
                 WHERE id = p_id
                   AND last_claim_id = p_claim_id
                   AND cleaned_at_utc IS NULL;

                RETURN FOUND;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_hobbies.complete_gallery_orphan(uuid,uuid,timestamptz) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_hobbies.complete_gallery_orphan(uuid,uuid,timestamptz);
            DROP FUNCTION IF EXISTS andril_hobbies.claim_due_gallery_orphans(integer,uuid,timestamptz);
            DROP FUNCTION IF EXISTS andril_hobbies.enqueue_gallery_orphan(uuid,uuid,text,varchar,timestamptz);
            DROP TABLE IF EXISTS andril_hobbies.gallery_orphan_queue;
            """);
    }
}
