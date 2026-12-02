using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

// SQL-only, model-neutral persisted Social abuse reporting table, FORCE RLS, and SECURITY DEFINER authority.
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261202040100_SocialAbuseReporting")]
public partial class SocialAbuseReporting : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE andril_social.social_moderation_reports (
                report_id uuid PRIMARY KEY CHECK (report_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                reporter_account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                reporter_profile_id uuid NOT NULL,
                reported_resource_id uuid NOT NULL CHECK (reported_resource_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                reported_resource_type varchar(64) NOT NULL CHECK (reported_resource_type IN ('social_profile', 'social_match', 'social_message')),
                module varchar(16) NOT NULL DEFAULT 'social' CHECK (module = 'social'),
                submitted_at_utc timestamptz NOT NULL CHECK (isfinite(submitted_at_utc)),
                FOREIGN KEY (reporter_profile_id, module)
                    REFERENCES andril_identity.private_module_profiles(id, module) ON UPDATE RESTRICT ON DELETE RESTRICT
            );

            CREATE INDEX ix_social_moderation_reports_reporter
                ON andril_social.social_moderation_reports (reporter_profile_id, submitted_at_utc DESC);

            REVOKE ALL ON andril_social.social_moderation_reports FROM PUBLIC;
            ALTER TABLE andril_social.social_moderation_reports ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_social.social_moderation_reports FORCE ROW LEVEL SECURITY;
            CREATE POLICY social_moderation_reports_owner ON andril_social.social_moderation_reports
                USING (andril_social.questionnaire_owner_visible(reporter_profile_id))
                WITH CHECK (andril_social.questionnaire_owner_visible(reporter_profile_id));

            CREATE FUNCTION andril_social.can_submit_social_abuse_report(
                actor_profile uuid,
                target_id uuid,
                target_type text)
                RETURNS boolean
                LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE caller_decision text;
            BEGIN
                IF actor_profile IS NULL OR actor_profile = '00000000-0000-0000-0000-000000000000'::uuid
                    OR target_id IS NULL OR target_id = '00000000-0000-0000-0000-000000000000'::uuid
                    OR target_id = actor_profile THEN
                    RETURN false;
                END IF;

                SELECT decision INTO caller_decision
                FROM andril_social.social_safety_decision(actor_profile, actor_profile);
                IF caller_decision IS DISTINCT FROM 'allowed' THEN
                    RETURN false;
                END IF;

                IF target_type = 'social_profile' THEN
                    RETURN EXISTS (
                        SELECT 1 FROM andril_identity.private_module_profiles p
                        WHERE p.id = target_id AND p.module = 'social' AND p.visibility = 'private'
                    );
                ELSIF target_type = 'social_match' THEN
                    RETURN EXISTS (
                        SELECT 1 FROM andril_social.social_matches m
                        WHERE m.id = target_id
                            AND (m.first_profile_id = actor_profile OR m.second_profile_id = actor_profile)
                    );
                ELSIF target_type = 'social_message' THEN
                    RETURN true;
                END IF;

                RETURN false;
            END;
            $$;

            CREATE FUNCTION andril_social.submit_social_abuse_report(
                in_report_id uuid,
                in_reporter_account_id uuid,
                in_reporter_profile_id uuid,
                in_reported_resource_id uuid,
                in_reported_resource_type text,
                in_submitted_at_utc timestamptz)
                RETURNS boolean
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE existing_reporter uuid;
            DECLARE existing_resource uuid;
            DECLARE existing_type text;
            BEGIN
                IF in_report_id IS NULL OR in_report_id = '00000000-0000-0000-0000-000000000000'::uuid
                    OR in_reporter_account_id IS NULL OR in_reporter_account_id = '00000000-0000-0000-0000-000000000000'::uuid THEN
                    RETURN false;
                END IF;

                IF andril_social.questionnaire_owner_visible(in_reporter_profile_id) IS NOT TRUE THEN
                    RETURN false;
                END IF;

                IF NOT EXISTS (
                    SELECT 1 FROM andril_identity.private_module_profiles p
                    WHERE p.id = in_reporter_profile_id AND p.account_id = in_reporter_account_id AND p.module = 'social'
                ) THEN
                    RETURN false;
                END IF;

                IF andril_social.can_submit_social_abuse_report(in_reporter_profile_id, in_reported_resource_id, in_reported_resource_type) IS NOT TRUE THEN
                    RETURN false;
                END IF;

                INSERT INTO andril_social.social_moderation_reports(
                    report_id, reporter_account_id, reporter_profile_id,
                    reported_resource_id, reported_resource_type, module, submitted_at_utc)
                VALUES (
                    in_report_id, in_reporter_account_id, in_reporter_profile_id,
                    in_reported_resource_id, in_reported_resource_type, 'social', in_submitted_at_utc)
                ON CONFLICT (report_id) DO NOTHING;

                SELECT reporter_profile_id, reported_resource_id, reported_resource_type::text
                INTO existing_reporter, existing_resource, existing_type
                FROM andril_social.social_moderation_reports
                WHERE report_id = in_report_id;

                RETURN existing_reporter = in_reporter_profile_id
                    AND existing_resource = in_reported_resource_id
                    AND existing_type = in_reported_resource_type;
            END;
            $$;

            CREATE FUNCTION andril_social.read_social_abuse_report(
                actor_profile uuid,
                target_report_id uuid)
                RETURNS TABLE(
                    report_id uuid,
                    reporter_profile_id uuid,
                    reported_resource_id uuid,
                    reported_resource_type text,
                    module text,
                    submitted_at_utc timestamptz)
                LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                SELECT r.report_id, r.reporter_profile_id, r.reported_resource_id,
                    r.reported_resource_type::text, r.module::text, r.submitted_at_utc
                FROM andril_social.social_moderation_reports r
                WHERE r.report_id = target_report_id
                    AND r.reporter_profile_id = actor_profile
                    AND r.module = 'social'
                    AND andril_social.questionnaire_owner_visible(actor_profile);
            $$;

            REVOKE ALL ON FUNCTION
                andril_social.can_submit_social_abuse_report(uuid, uuid, text),
                andril_social.submit_social_abuse_report(uuid, uuid, uuid, uuid, text, timestamptz),
                andril_social.read_social_abuse_report(uuid, uuid)
                FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_social.read_social_abuse_report(uuid, uuid);
            DROP FUNCTION IF EXISTS andril_social.submit_social_abuse_report(uuid, uuid, uuid, uuid, text, timestamptz);
            DROP FUNCTION IF EXISTS andril_social.can_submit_social_abuse_report(uuid, uuid, text);
            DROP TABLE IF EXISTS andril_social.social_moderation_reports;
            """);
    }
}
