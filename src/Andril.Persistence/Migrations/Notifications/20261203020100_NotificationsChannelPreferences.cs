using System;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Notifications;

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
                module varchar(16) COLLATE "C" NOT NULL CHECK (module IN ('learning','hobbies','social')),
                profile_id uuid NOT NULL REFERENCES andril_identity.private_module_profiles(id) ON DELETE RESTRICT,
                in_app_enabled boolean NOT NULL,
                push_enabled boolean NOT NULL,
                email_enabled boolean NOT NULL,
                PRIMARY KEY (module, profile_id)
            );
            REVOKE ALL ON andril_notifications.channel_preferences FROM PUBLIC;
            ALTER TABLE andril_notifications.channel_preferences ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_notifications.channel_preferences FORCE ROW LEVEL SECURITY;
            CREATE POLICY notification_channel_preferences_rpc_owner ON andril_notifications.channel_preferences
                TO CURRENT_USER USING (true) WITH CHECK (true);

            -- Private helper: neither supplied profile IDs nor a preference row grant module access.
            CREATE FUNCTION andril_notifications.channel_preference_scope_active(p_module varchar, p_profile uuid)
            RETURNS boolean LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
                SELECT EXISTS (
                    SELECT 1 FROM andril_identity.private_module_profiles p
                    JOIN andril_identity.account_module_lifecycles l
                      ON l.account_id = p.account_id AND l.module = p.module
                    JOIN andril_identity.account_owner_states o ON o.account_id = p.account_id
                    JOIN andril_identity.account_starter_memberships s
                      ON s.account_id = p.account_id AND s.module = p.module
                    LEFT JOIN andril_identity.account_demographics d ON d.account_id = p.account_id
                    WHERE p.id = p_profile AND p.module = p_module
                      AND l.state = 'active' AND o.state = 'Active'
                      AND (p.module <> 'social' OR
                          (s.social_opt_in_at_utc IS NOT NULL AND d.date_of_birth IS NOT NULL
                           AND d.date_of_birth <= (CURRENT_DATE - INTERVAL '18 years')::date)))
            $fn$;
            REVOKE ALL ON FUNCTION andril_notifications.channel_preference_scope_active(varchar,uuid) FROM PUBLIC;

            CREATE FUNCTION andril_notifications.set_channel_preferences(
                p_account uuid, p_module varchar, p_profile uuid,
                p_in_app boolean, p_push boolean, p_email boolean)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF p_account IS NULL OR p_module IS NULL OR p_profile IS NULL
                  OR p_in_app IS NULL OR p_push IS NULL OR p_email IS NULL
                  OR NOT EXISTS (SELECT 1 FROM andril_identity.private_module_profiles p
                                 WHERE p.id = p_profile AND p.account_id = p_account AND p.module = p_module)
                  OR NOT andril_notifications.channel_preference_scope_active(p_module,p_profile)
                THEN RETURN false; END IF;
                INSERT INTO andril_notifications.channel_preferences
                    (module,profile_id,in_app_enabled,push_enabled,email_enabled)
                VALUES (p_module,p_profile,p_in_app,p_push,p_email)
                ON CONFLICT (module,profile_id) DO UPDATE SET
                    in_app_enabled = EXCLUDED.in_app_enabled,
                    push_enabled = EXCLUDED.push_enabled,
                    email_enabled = EXCLUDED.email_enabled;
                RETURN true;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_notifications.set_channel_preferences(uuid,varchar,uuid,boolean,boolean,boolean) FROM PUBLIC;

            CREATE FUNCTION andril_notifications.read_channel_preferences(p_module varchar, p_profile uuid)
            RETURNS TABLE (in_app_enabled boolean,push_enabled boolean,email_enabled boolean)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
                SELECT c.in_app_enabled,c.push_enabled,c.email_enabled
                FROM andril_notifications.channel_preferences c
                WHERE c.module = p_module AND c.profile_id = p_profile
                  AND andril_notifications.channel_preference_scope_active(p_module,p_profile)
            $fn$;
            REVOKE ALL ON FUNCTION andril_notifications.read_channel_preferences(varchar,uuid) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_notifications.read_channel_preferences(varchar,uuid);
            DROP FUNCTION IF EXISTS andril_notifications.set_channel_preferences(uuid,varchar,uuid,boolean,boolean,boolean);
            DROP FUNCTION IF EXISTS andril_notifications.channel_preference_scope_active(varchar,uuid);
            DROP TABLE IF EXISTS andril_notifications.channel_preferences;
            """);
    }
}
