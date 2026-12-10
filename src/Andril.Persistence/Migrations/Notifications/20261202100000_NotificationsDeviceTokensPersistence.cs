using System;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Notifications;

/// <summary>
/// Persisted push device-token registration lifecycle (`B04-T23`) keeping only SHA-256 token digests
/// in `andril_notifications.device_tokens` under `FORCE ROW LEVEL SECURITY` and `SECURITY DEFINER`
/// ownership-scoped functions without changing `NotificationsDbContext` entity model isolation.
/// </summary>
[DbContext(typeof(NotificationsDbContext))]
[Migration("20261202100000_NotificationsDeviceTokensPersistence")]
public partial class NotificationsDeviceTokensPersistence : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity("Andril.Persistence.Repositories.Communication.NotificationPersistenceRecord", b =>
        {
            b.Property<DateTimeOffset>("CreatedAtUtc").HasColumnType("timestamp with time zone").HasColumnName("created_at_utc");
            b.Property<Guid>("Id").HasColumnType("uuid").HasColumnName("id");
            b.Property<string>("Module").IsRequired().HasColumnType("character varying(16)").HasColumnName("module");
            b.Property<string>("Preview").HasColumnType("text").HasColumnName("preview");
            b.Property<DateTimeOffset?>("ReadAtUtc").HasColumnType("timestamp with time zone").HasColumnName("read_at_utc");
            b.Property<Guid>("RecipientModuleProfileId").HasColumnType("uuid").HasColumnName("recipient_module_profile_id");
            b.Property<string>("Title").IsRequired().HasColumnType("text").HasColumnName("title");
            b.Property<string>("Type").IsRequired().HasColumnType("text").HasColumnName("type");
            b.HasKey("Id").HasName("pk_notifications");
            b.HasIndex("RecipientModuleProfileId", "Module", "CreatedAtUtc", "Id")
                .HasDatabaseName("ix_notifications_profile_module_created_id");
            b.ToTable("notifications", "andril_notifications");
        });
    }

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE andril_notifications.device_tokens (
                registration_id uuid PRIMARY KEY
                    CHECK (registration_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                account_id uuid NOT NULL
                    REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                module character varying(16) COLLATE "C" NOT NULL
                    CHECK (module IN ('learning', 'hobbies', 'social')),
                recipient_module_profile_id uuid NOT NULL
                    CHECK (recipient_module_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                provider_token_hash character varying(64) COLLATE "C" NOT NULL UNIQUE
                    CHECK (provider_token_hash COLLATE "C" ~ '^[0-9a-f]{64}$'),
                is_active boolean NOT NULL DEFAULT true,
                updated_at_utc timestamptz NOT NULL CHECK (isfinite(updated_at_utc)),
                revoked_at_utc timestamptz NULL
                    CHECK (revoked_at_utc IS NULL OR isfinite(revoked_at_utc)),
                CONSTRAINT ck_notification_device_tokens_state CHECK
                    ((is_active AND revoked_at_utc IS NULL) OR (NOT is_active AND revoked_at_utc IS NOT NULL))
            );

            CREATE INDEX ix_notification_device_tokens_owner_scope
                ON andril_notifications.device_tokens(account_id, module, recipient_module_profile_id)
                WHERE is_active;

            REVOKE ALL ON andril_notifications.device_tokens FROM PUBLIC;
            ALTER TABLE andril_notifications.device_tokens ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_notifications.device_tokens FORCE ROW LEVEL SECURITY;
            CREATE POLICY notifications_device_tokens_owner ON andril_notifications.device_tokens
                TO CURRENT_USER USING (true) WITH CHECK (true);

            CREATE FUNCTION andril_notifications.register_device_token(
                p_account_id uuid,
                p_module varchar,
                p_profile_id uuid,
                p_registration_id uuid,
                p_token_hash varchar,
                p_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            DECLARE
                v_hash varchar(64);
                v_existing_owner uuid;
                v_existing_module varchar(16);
                v_existing_profile uuid;
                v_existing_active boolean;
            BEGIN
                IF p_account_id IS NULL OR p_account_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR p_profile_id IS NULL OR p_profile_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR p_registration_id IS NULL OR p_registration_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR p_module IS NULL OR p_module NOT IN ('learning', 'hobbies', 'social')
                   OR p_token_hash IS NULL OR p_now IS NULL OR NOT isfinite(p_now) THEN
                    RETURN false;
                END IF;

                v_hash := lower(btrim(p_token_hash));
                IF v_hash COLLATE "C" !~ '^[0-9a-f]{64}$' THEN
                    RETURN false;
                END IF;

                -- Deny if another active registration owns the same hashed provider token.
                IF EXISTS (
                    SELECT 1 FROM andril_notifications.device_tokens t
                     WHERE t.provider_token_hash = v_hash
                       AND t.registration_id <> p_registration_id
                ) THEN
                    RETURN false;
                END IF;

                SELECT t.account_id, t.module, t.recipient_module_profile_id, t.is_active
                  INTO v_existing_owner, v_existing_module, v_existing_profile, v_existing_active
                  FROM andril_notifications.device_tokens t
                 WHERE t.registration_id = p_registration_id
                 FOR UPDATE;

                IF FOUND THEN
                    IF v_existing_owner <> p_account_id
                       OR v_existing_module <> p_module
                       OR v_existing_profile <> p_profile_id
                       OR NOT v_existing_active THEN
                        RETURN false;
                    END IF;

                    UPDATE andril_notifications.device_tokens
                       SET provider_token_hash = v_hash,
                           updated_at_utc = GREATEST(updated_at_utc, p_now)
                     WHERE registration_id = p_registration_id;
                    RETURN true;
                END IF;

                INSERT INTO andril_notifications.device_tokens(
                    registration_id, account_id, module, recipient_module_profile_id,
                    provider_token_hash, is_active, updated_at_utc, revoked_at_utc)
                VALUES (
                    p_registration_id, p_account_id, p_module, p_profile_id,
                    v_hash, true, p_now, NULL);

                RETURN true;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_notifications.register_device_token(uuid,varchar,uuid,uuid,varchar,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_notifications.revoke_device_token(
                p_account_id uuid,
                p_module varchar,
                p_profile_id uuid,
                p_registration_id uuid,
                p_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF p_account_id IS NULL OR p_profile_id IS NULL OR p_registration_id IS NULL
                   OR p_module IS NULL OR p_module NOT IN ('learning', 'hobbies', 'social')
                   OR p_now IS NULL OR NOT isfinite(p_now) THEN
                    RETURN false;
                END IF;

                UPDATE andril_notifications.device_tokens
                   SET is_active = false,
                       revoked_at_utc = p_now,
                       updated_at_utc = GREATEST(updated_at_utc, p_now)
                 WHERE registration_id = p_registration_id
                   AND account_id = p_account_id
                   AND module = p_module
                   AND recipient_module_profile_id = p_profile_id
                   AND is_active;

                RETURN FOUND;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_notifications.revoke_device_token(uuid,varchar,uuid,uuid,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_notifications.is_active_device_registration(
                p_account_id uuid,
                p_module varchar,
                p_profile_id uuid,
                p_registration_id uuid)
            RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
                SELECT EXISTS (
                    SELECT 1
                      FROM andril_notifications.device_tokens t
                     WHERE t.registration_id = p_registration_id
                       AND t.account_id = p_account_id
                       AND t.module = p_module
                       AND t.recipient_module_profile_id = p_profile_id
                       AND t.is_active
                       AND t.revoked_at_utc IS NULL
                )
            $fn$;
            REVOKE ALL ON FUNCTION andril_notifications.is_active_device_registration(uuid,varchar,uuid,uuid) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_notifications.is_active_device_registration(uuid,varchar,uuid,uuid);
            DROP FUNCTION IF EXISTS andril_notifications.revoke_device_token(uuid,varchar,uuid,uuid,timestamptz);
            DROP FUNCTION IF EXISTS andril_notifications.register_device_token(uuid,varchar,uuid,uuid,varchar,timestamptz);
            DROP TABLE IF EXISTS andril_notifications.device_tokens;
            """);
    }
}
