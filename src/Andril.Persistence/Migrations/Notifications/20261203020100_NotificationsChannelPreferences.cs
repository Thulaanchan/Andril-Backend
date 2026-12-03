using System;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Notifications;

/// <summary>
/// Persisted module-scoped notification channel preferences (<c>B05-T13</c>) stored under
/// <c>FORCE ROW LEVEL SECURITY</c> and <c>SECURITY DEFINER</c> helpers while keeping
/// <see cref="NotificationsDbContext"/> single-entity isolation intact.
/// </summary>
[DbContext(typeof(NotificationsDbContext))]
[Migration("20261203020100_NotificationsChannelPreferences")]
public partial class NotificationsChannelPreferences : Migration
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
            CREATE TABLE andril_notifications.channel_preferences (
                recipient_module_profile_id uuid NOT NULL
                    CHECK (recipient_module_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                module character varying(16) COLLATE "C" NOT NULL
                    CHECK (module IN ('learning', 'hobbies', 'social')),
                in_app_enabled boolean NOT NULL DEFAULT true,
                push_enabled boolean NOT NULL DEFAULT false,
                email_enabled boolean NOT NULL DEFAULT false,
                updated_at_utc timestamptz NOT NULL CHECK (isfinite(updated_at_utc)),
                CONSTRAINT pk_notification_channel_preferences PRIMARY KEY (recipient_module_profile_id, module)
            );

            REVOKE ALL ON andril_notifications.channel_preferences FROM PUBLIC;
            ALTER TABLE andril_notifications.channel_preferences ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_notifications.channel_preferences FORCE ROW LEVEL SECURITY;
            CREATE POLICY notifications_channel_preferences_owner ON andril_notifications.channel_preferences
                TO CURRENT_USER USING (true) WITH CHECK (true);

            CREATE FUNCTION andril_notifications.channel_preference_scope_active(
                p_profile_id uuid,
                p_module varchar)
            RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
                SELECT EXISTS (
                    SELECT 1
                    FROM andril_identity.private_module_profiles p
                    JOIN andril_identity.account_owner_states l ON l.account_id = p.account_id
                    JOIN andril_identity.account_module_lifecycles ml ON ml.account_id = p.account_id AND ml.module = p.module
                    JOIN andril_identity.account_starter_memberships s ON s.account_id = p.account_id AND s.module = p.module
                    LEFT JOIN andril_identity.account_demographics d ON d.account_id = p.account_id
                    WHERE p.id = p_profile_id
                      AND p.module = p_module
                      AND p.visibility = 'private'
                      AND l.state = 'Active'
                      AND ml.state = 'active'
                      AND (
                          p.module <> 'social'
                          OR (
                              s.social_opt_in_at_utc IS NOT NULL
                              AND d.date_of_birth IS NOT NULL
                              AND d.date_of_birth <= (CURRENT_DATE - INTERVAL '18 years')::date
                          )
                      )
                );
            $fn$;
            REVOKE ALL ON FUNCTION andril_notifications.channel_preference_scope_active(uuid, varchar) FROM PUBLIC;

            CREATE FUNCTION andril_notifications.read_channel_preferences(
                p_profile_id uuid,
                p_module varchar)
            RETURNS TABLE(
                in_app_enabled boolean,
                push_enabled boolean,
                email_enabled boolean,
                updated_at_utc timestamptz)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
                SELECT cp.in_app_enabled, cp.push_enabled, cp.email_enabled, cp.updated_at_utc
                FROM andril_notifications.channel_preferences cp
                WHERE cp.recipient_module_profile_id = p_profile_id
                  AND cp.module = p_module
                  AND andril_notifications.channel_preference_scope_active(p_profile_id, p_module);
            $fn$;
            REVOKE ALL ON FUNCTION andril_notifications.read_channel_preferences(uuid, varchar) FROM PUBLIC;

            CREATE FUNCTION andril_notifications.upsert_channel_preferences(
                p_account_id uuid,
                p_profile_id uuid,
                p_module varchar,
                p_in_app boolean,
                p_push boolean,
                p_email boolean,
                p_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF p_account_id IS NULL OR p_profile_id IS NULL
                   OR p_module NOT IN ('learning', 'hobbies', 'social')
                   OR p_in_app IS NULL OR p_push IS NULL OR p_email IS NULL
                   OR p_now IS NULL OR NOT isfinite(p_now) THEN
                    RETURN false;
                END IF;

                IF NOT EXISTS (
                    SELECT 1
                    FROM andril_identity.private_module_profiles p
                    WHERE p.id = p_profile_id
                      AND p.account_id = p_account_id
                      AND p.module = p_module
                ) OR NOT andril_notifications.channel_preference_scope_active(p_profile_id, p_module) THEN
                    RETURN false;
                END IF;

                INSERT INTO andril_notifications.channel_preferences(
                    recipient_module_profile_id, module, in_app_enabled, push_enabled, email_enabled, updated_at_utc)
                VALUES (p_profile_id, p_module, p_in_app, p_push, p_email, p_now)
                ON CONFLICT (recipient_module_profile_id, module) DO UPDATE
                    SET in_app_enabled = EXCLUDED.in_app_enabled,
                        push_enabled = EXCLUDED.push_enabled,
                        email_enabled = EXCLUDED.email_enabled,
                        updated_at_utc = EXCLUDED.updated_at_utc;

                RETURN true;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_notifications.upsert_channel_preferences(uuid, uuid, varchar, boolean, boolean, boolean, timestamptz) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_notifications.upsert_channel_preferences(uuid, uuid, varchar, boolean, boolean, boolean, timestamptz);
            DROP FUNCTION IF EXISTS andril_notifications.read_channel_preferences(uuid, varchar);
            DROP FUNCTION IF EXISTS andril_notifications.channel_preference_scope_active(uuid, varchar);
            DROP TABLE IF EXISTS andril_notifications.channel_preferences;
            """);
    }
}
