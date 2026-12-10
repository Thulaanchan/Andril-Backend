using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

// Candidate only: M2 must approve function ownership and an explicit runtime EXECUTE grant.
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261209020000_ModerationReviewerQueueAccess")]
public partial class ModerationReviewerQueueAccess : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION andril_moderation.read_reviewer_case_queue(
                in_account_id uuid, in_module text, in_limit integer)
            RETURNS TABLE (
                grant_revision uuid,
                case_id uuid,
                source_report_id uuid,
                module_scope text,
                opened_at_utc timestamptz,
                state integer,
                case_revision bigint,
                assignment_revision bigint,
                evidence_revision bigint,
                assigned_reviewer_account_id uuid,
                decision_id uuid,
                decision_kind integer,
                decision_actor_account_id uuid,
                decided_at_utc timestamptz)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                WITH permitted_grant AS MATERIALIZED (
                    SELECT g.grant_revision
                    FROM andril_moderation.reviewer_grants AS g
                    WHERE g.reviewer_account_id = in_account_id
                      AND g.module = in_module
                      AND g.is_active
                      AND g.can_inspect_metadata
                      AND in_account_id <> '00000000-0000-0000-0000-000000000000'::uuid
                      AND in_module IN ('learning', 'hobbies', 'social')
                      AND in_limit BETWEEN 1 AND 50
                )
                SELECT g.grant_revision, c.case_id, c.source_report_id,
                       COALESCE(c.module::text, in_module), c.created_at_utc,
                       c.state, c.case_revision, c.assignment_revision,
                       c.evidence_revision, c.assigned_reviewer_account_id,
                       c.decision_id, c.decision_kind, c.decision_actor_account_id,
                       c.decided_at_utc
                FROM permitted_grant AS g
                LEFT JOIN LATERAL (
                    SELECT c.*
                    FROM andril_moderation.cases AS c
                    WHERE c.module = in_module
                    ORDER BY c.created_at_utc DESC, c.case_id
                    LIMIT in_limit
                ) AS c ON true;
            $$;

            CREATE FUNCTION andril_moderation.reviewer_queue_grant_current(
                in_account_id uuid, in_module text, in_grant_revision uuid)
            RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                SELECT EXISTS (
                    SELECT 1 FROM andril_moderation.reviewer_grants AS g
                    WHERE g.reviewer_account_id = in_account_id
                      AND g.module = in_module
                      AND g.is_active
                      AND g.can_inspect_metadata
                      AND g.grant_revision = in_grant_revision
                      AND in_account_id <> '00000000-0000-0000-0000-000000000000'::uuid
                      AND in_grant_revision <> '00000000-0000-0000-0000-000000000000'::uuid
                      AND in_module IN ('learning', 'hobbies', 'social')
                );
            $$;

            REVOKE ALL ON FUNCTION andril_moderation.read_reviewer_case_queue(uuid, text, integer) FROM PUBLIC;
            REVOKE ALL ON FUNCTION andril_moderation.reviewer_queue_grant_current(uuid, text, uuid) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_moderation.reviewer_queue_grant_current(uuid, text, uuid);
            DROP FUNCTION IF EXISTS andril_moderation.read_reviewer_case_queue(uuid, text, integer);
            """);
    }
}
