using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.HobbiesMap;

/// <summary>
/// Hardens schema privileges, fail-closed Row Level Security policies, and append-only/owner
/// constraints across Hobbies Map, Map Private Media, Moderation, and Flight Points Ledger tables.
/// </summary>
public partial class HardenHobbiesMapAndFlightPointsSecurity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            REVOKE ALL ON SCHEMA andril_hobbies FROM PUBLIC;
            REVOKE ALL ON TABLE
                andril_hobbies.flight_point_ledger,
                andril_hobbies.map_attractions,
                andril_hobbies.map_attraction_lifecycle,
                andril_hobbies.map_attraction_lifecycle_receipts,
                andril_hobbies.map_attraction_lifecycle_audit,
                andril_hobbies.map_contribution_capture_sessions,
                andril_hobbies.map_contributions,
                andril_hobbies.map_private_media,
                andril_hobbies.map_moderation_receipts,
                andril_hobbies.map_moderation_audit
            FROM PUBLIC;

            DO $$
            DECLARE
                role_name text;
                tbl text;
            BEGIN
                FOREACH role_name IN ARRAY ARRAY['anon', 'authenticated'] LOOP
                    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = role_name) THEN
                        EXECUTE format('REVOKE ALL ON SCHEMA andril_hobbies FROM %I', role_name);
                        FOREACH tbl IN ARRAY ARRAY[
                            'flight_point_ledger', 'map_attractions', 'map_attraction_lifecycle',
                            'map_attraction_lifecycle_receipts', 'map_attraction_lifecycle_audit',
                            'map_contribution_capture_sessions', 'map_contributions',
                            'map_private_media', 'map_moderation_receipts', 'map_moderation_audit']
                        LOOP
                            EXECUTE format('REVOKE ALL ON TABLE andril_hobbies.%I FROM %I', tbl, role_name);
                        END LOOP;
                    END IF;
                END LOOP;
            END $$;

            ALTER TABLE andril_hobbies.flight_point_ledger ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.map_attractions ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.map_attraction_lifecycle ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.map_attraction_lifecycle_receipts ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.map_attraction_lifecycle_audit ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.map_contribution_capture_sessions ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.map_contributions ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.map_private_media ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.map_moderation_receipts ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.map_moderation_audit ENABLE ROW LEVEL SECURITY;

            -- Flight Points ledger: strict owner read & append-only insert; no UPDATE/DELETE RLS policies for non-owners.
            CREATE POLICY flight_points_owner_select ON andril_hobbies.flight_point_ledger
                FOR SELECT
                USING (owner_hobbies_module_profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid);

            CREATE POLICY flight_points_owner_insert ON andril_hobbies.flight_point_ledger
                FOR INSERT
                WITH CHECK (
                    owner_hobbies_module_profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid
                    AND (
                        reversed_entry_id IS NULL
                        OR EXISTS (
                            SELECT 1 FROM andril_hobbies.flight_point_ledger orig
                            WHERE orig.ledger_entry_id = flight_point_ledger.reversed_entry_id
                              AND orig.owner_hobbies_module_profile_id = flight_point_ledger.owner_hobbies_module_profile_id
                        )
                    )
                );

            -- Capture sessions, contributions, and private media: strict owner-scoped access.
            CREATE POLICY map_capture_sessions_owner_scope ON andril_hobbies.map_contribution_capture_sessions
                USING (owner_hobbies_module_profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid)
                WITH CHECK (owner_hobbies_module_profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid);

            CREATE POLICY map_contributions_owner_select ON andril_hobbies.map_contributions
                FOR SELECT
                USING (owner_hobbies_module_profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid);

            CREATE POLICY map_contributions_owner_insert ON andril_hobbies.map_contributions
                FOR INSERT
                WITH CHECK (owner_hobbies_module_profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid);

            CREATE POLICY map_private_media_owner_select ON andril_hobbies.map_private_media
                FOR SELECT
                USING (
                    profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid
                    AND subject_id = nullif(current_setting('andril.subject', true), '')::uuid
                );

            CREATE POLICY map_private_media_owner_insert ON andril_hobbies.map_private_media
                FOR INSERT
                WITH CHECK (
                    profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid
                    AND subject_id = nullif(current_setting('andril.subject', true), '')::uuid
                );

            CREATE POLICY map_private_media_owner_update ON andril_hobbies.map_private_media
                FOR UPDATE
                USING (
                    profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid
                    AND subject_id = nullif(current_setting('andril.subject', true), '')::uuid
                )
                WITH CHECK (
                    profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid
                    AND subject_id = nullif(current_setting('andril.subject', true), '')::uuid
                );

            -- Map moderation receipts and audit: append-only reviewer/owner visibility; no UPDATE/DELETE via RLS.
            CREATE POLICY map_moderation_receipts_select ON andril_hobbies.map_moderation_receipts
                FOR SELECT
                USING (
                    reviewer_subject = nullif(current_setting('andril.reviewer_subject', true), '')::uuid
                    OR profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid
                );

            CREATE POLICY map_moderation_receipts_insert ON andril_hobbies.map_moderation_receipts
                FOR INSERT
                WITH CHECK (reviewer_subject = nullif(current_setting('andril.reviewer_subject', true), '')::uuid);

            CREATE POLICY map_moderation_audit_select ON andril_hobbies.map_moderation_audit
                FOR SELECT
                USING (EXISTS (
                    SELECT 1 FROM andril_hobbies.map_moderation_receipts r
                    WHERE r.decision_id = map_moderation_audit.decision_id
                ));

            CREATE POLICY map_moderation_audit_insert ON andril_hobbies.map_moderation_audit
                FOR INSERT
                WITH CHECK (EXISTS (
                    SELECT 1 FROM andril_hobbies.map_moderation_receipts r
                    WHERE r.decision_id = map_moderation_audit.decision_id
                      AND r.reviewer_subject = nullif(current_setting('andril.reviewer_subject', true), '')::uuid
                ));

            -- Attraction catalogue and trigger-protected lifecycle tables (restricted to SELECT/permitted DML; DELETE/TRUNCATE blocked).
            CREATE POLICY map_attractions_read ON andril_hobbies.map_attractions
                FOR SELECT
                USING (true);

            CREATE POLICY map_attraction_lifecycle_read ON andril_hobbies.map_attraction_lifecycle
                FOR SELECT
                USING (true);

            CREATE POLICY map_attraction_lifecycle_update ON andril_hobbies.map_attraction_lifecycle
                FOR UPDATE
                USING (true)
                WITH CHECK (true);

            CREATE POLICY map_attraction_lifecycle_receipts_read ON andril_hobbies.map_attraction_lifecycle_receipts
                FOR SELECT
                USING (true);

            CREATE POLICY map_attraction_lifecycle_receipts_insert ON andril_hobbies.map_attraction_lifecycle_receipts
                FOR INSERT
                WITH CHECK (true);

            CREATE POLICY map_attraction_lifecycle_audit_read ON andril_hobbies.map_attraction_lifecycle_audit
                FOR SELECT
                USING (true);

            CREATE POLICY map_attraction_lifecycle_audit_insert ON andril_hobbies.map_attraction_lifecycle_audit
                FOR INSERT
                WITH CHECK (true);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Map and Flight Points security hardening migration is forward-only.");
}
