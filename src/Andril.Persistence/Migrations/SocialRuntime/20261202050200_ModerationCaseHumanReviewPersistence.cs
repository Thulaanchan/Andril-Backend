using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

// SQL-only, model-neutral Moderation Case human-review persistence, dedicated reviewer grants & FORCE RLS.
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261202050200_ModerationCaseHumanReviewPersistence")]
public partial class ModerationCaseHumanReviewPersistence : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE SCHEMA IF NOT EXISTS andril_moderation;
            REVOKE ALL ON SCHEMA andril_moderation FROM PUBLIC;

            CREATE TABLE andril_moderation.reviewer_grants (
                reviewer_account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE CASCADE,
                module varchar(16) NOT NULL CHECK (module IN ('learning', 'hobbies', 'social')),
                grant_revision uuid NOT NULL CHECK (grant_revision <> '00000000-0000-0000-0000-000000000000'::uuid),
                can_inspect_metadata boolean NOT NULL DEFAULT false,
                can_assign_reviewer boolean NOT NULL DEFAULT false,
                can_inspect_evidence boolean NOT NULL DEFAULT false,
                can_record_decision boolean NOT NULL DEFAULT false,
                is_active boolean NOT NULL DEFAULT true,
                updated_at_utc timestamptz NOT NULL CHECK (isfinite(updated_at_utc)),
                PRIMARY KEY (reviewer_account_id, module)
            );

            CREATE TABLE andril_moderation.cases (
                case_id uuid PRIMARY KEY CHECK (case_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                source_report_id uuid NOT NULL CHECK (source_report_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                module varchar(16) NOT NULL CHECK (module IN ('learning', 'hobbies', 'social')),
                target_resource_id uuid NOT NULL CHECK (target_resource_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                target_resource_type varchar(64) NOT NULL CHECK (length(btrim(target_resource_type)) > 0),
                minimized_summary_digest text NOT NULL CHECK (length(btrim(minimized_summary_digest)) > 0),
                state integer NOT NULL CHECK (state BETWEEN 1 AND 4),
                case_revision bigint NOT NULL CHECK (case_revision > 0),
                assignment_revision bigint NOT NULL CHECK (assignment_revision > 0),
                evidence_revision bigint NOT NULL CHECK (evidence_revision > 0),
                assigned_reviewer_account_id uuid NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                decision_id uuid NULL,
                decision_kind integer NULL CHECK (decision_kind IS NULL OR decision_kind BETWEEN 1 AND 4),
                decision_actor_account_id uuid NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                decided_at_utc timestamptz NULL CHECK (decided_at_utc IS NULL OR isfinite(decided_at_utc)),
                created_at_utc timestamptz NOT NULL CHECK (isfinite(created_at_utc)),
                UNIQUE (source_report_id, module)
            );

            CREATE TABLE andril_moderation.case_audit_events (
                audit_id uuid PRIMARY KEY CHECK (audit_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                case_id uuid NOT NULL REFERENCES andril_moderation.cases(case_id) ON DELETE RESTRICT,
                module varchar(16) NOT NULL CHECK (module IN ('learning', 'hobbies', 'social')),
                actor_account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                reviewer_grant_revision uuid NOT NULL CHECK (reviewer_grant_revision <> '00000000-0000-0000-0000-000000000000'::uuid),
                action integer NOT NULL CHECK (action BETWEEN 1 AND 4),
                case_revision bigint NOT NULL CHECK (case_revision > 0),
                assignment_revision bigint NOT NULL CHECK (assignment_revision > 0),
                evidence_revision bigint NULL CHECK (evidence_revision IS NULL OR evidence_revision > 0),
                recorded_at_utc timestamptz NOT NULL CHECK (isfinite(recorded_at_utc))
            );

            DO $$
            DECLARE tbl text;
            BEGIN
                FOREACH tbl IN ARRAY ARRAY['reviewer_grants', 'cases', 'case_audit_events']
                LOOP
                    EXECUTE format('REVOKE ALL ON andril_moderation.%I FROM PUBLIC', tbl);
                    EXECUTE format('ALTER TABLE andril_moderation.%I ENABLE ROW LEVEL SECURITY', tbl);
                    EXECUTE format('ALTER TABLE andril_moderation.%I FORCE ROW LEVEL SECURITY', tbl);
                    EXECUTE format('CREATE POLICY moderation_authority_owner ON andril_moderation.%I TO CURRENT_USER USING (true) WITH CHECK (true)', tbl);
                END LOOP;
            END;
            $$;

            CREATE FUNCTION andril_moderation.authorize_reviewer(
                in_account_id uuid,
                in_module text,
                in_case_id uuid,
                in_action integer)
                RETURNS TABLE(is_authorized boolean, grant_revision uuid)
                LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                SELECT true, g.grant_revision
                FROM andril_moderation.reviewer_grants g
                WHERE g.reviewer_account_id = in_account_id
                    AND g.module = in_module
                    AND g.is_active
                    AND in_case_id <> '00000000-0000-0000-0000-000000000000'::uuid
                    AND CASE in_action
                        WHEN 1 THEN g.can_inspect_metadata
                        WHEN 2 THEN g.can_assign_reviewer
                        WHEN 3 THEN g.can_inspect_evidence
                        WHEN 4 THEN g.can_record_decision
                        ELSE false
                    END;
            $$;

            REVOKE ALL ON FUNCTION andril_moderation.authorize_reviewer(uuid, text, uuid, integer) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_moderation.authorize_reviewer(uuid, text, uuid, integer);
            DROP TABLE IF EXISTS andril_moderation.case_audit_events;
            DROP TABLE IF EXISTS andril_moderation.cases;
            DROP TABLE IF EXISTS andril_moderation.reviewer_grants;
            """);
    }
}
