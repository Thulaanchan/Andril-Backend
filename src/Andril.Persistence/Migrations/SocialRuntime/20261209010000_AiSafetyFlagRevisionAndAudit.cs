using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

/// <summary>
/// Adds server-owned concurrency revision, atomic expected-revision validation,
/// idempotent decision replay, and durable audit records for AI safety flags (AD15).
/// </summary>
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261209010000_AiSafetyFlagRevisionAndAudit")]
public partial class AiSafetyFlagRevisionAndAudit : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE andril_moderation.ai_safety_flags
                ADD COLUMN IF NOT EXISTS revision bigint NOT NULL DEFAULT 1 CHECK (revision >= 1);

            CREATE TABLE IF NOT EXISTS andril_moderation.ai_safety_flag_audit (
                audit_id uuid PRIMARY KEY CHECK (audit_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                flag_id uuid NOT NULL REFERENCES andril_moderation.ai_safety_flags(flag_id) ON DELETE RESTRICT,
                module varchar(16) NOT NULL CHECK (module IN ('learning', 'hobbies', 'social')),
                decision_id uuid NOT NULL CHECK (decision_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                reviewer_account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                previous_status varchar(24) NOT NULL,
                new_status varchar(24) NOT NULL CHECK (new_status IN ('Cleared', 'ContentRemoved', 'AccountRestricted', 'Escalated')),
                previous_revision bigint NOT NULL CHECK (previous_revision >= 1),
                new_revision bigint NOT NULL CHECK (new_revision >= 2),
                decided_at_utc timestamptz NOT NULL CHECK (isfinite(decided_at_utc))
            );

            REVOKE ALL ON andril_moderation.ai_safety_flag_audit FROM PUBLIC;
            ALTER TABLE andril_moderation.ai_safety_flag_audit ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_moderation.ai_safety_flag_audit FORCE ROW LEVEL SECURITY;
            CREATE POLICY moderation_authority_owner ON andril_moderation.ai_safety_flag_audit
                TO CURRENT_USER USING (true) WITH CHECK (true);

            CREATE OR REPLACE FUNCTION andril_moderation.decide_ai_safety_flag_v2(
                in_flag_id uuid,
                in_reviewer_account_id uuid,
                in_module text,
                in_decision_id uuid,
                in_decision_status text,
                in_expected_revision bigint,
                in_decided_at timestamptz)
                RETURNS TABLE(
                    outcome text,
                    flag_id uuid,
                    decision_status text,
                    revision bigint,
                    decided_at_utc timestamptz)
                LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE
                v_authorized boolean;
                v_current_status varchar(24);
                v_current_revision bigint;
                v_current_decision_id uuid;
                v_current_reviewer_id uuid;
                v_current_decided_at timestamptz;
                v_new_revision bigint;
            BEGIN
                IF in_flag_id IS NULL OR in_flag_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR in_reviewer_account_id IS NULL OR in_reviewer_account_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR in_decision_id IS NULL OR in_decision_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR in_module NOT IN ('learning', 'hobbies', 'social')
                   OR in_decision_status NOT IN ('Cleared', 'ContentRemoved', 'AccountRestricted', 'Escalated')
                   OR (in_expected_revision IS NOT NULL AND in_expected_revision < 1)
                   OR in_decided_at IS NULL OR NOT isfinite(in_decided_at) THEN
                    RETURN QUERY SELECT 'InvalidRequest'::text, in_flag_id, NULL::text, NULL::bigint, NULL::timestamptz;
                    RETURN;
                END IF;

                SELECT ar.is_authorized INTO v_authorized
                  FROM andril_moderation.authorize_reviewer(in_reviewer_account_id, in_module, in_flag_id, 4) ar
                 LIMIT 1;

                IF NOT coalesce(v_authorized, false) THEN
                    RETURN QUERY SELECT 'ReviewerUnauthorized'::text, in_flag_id, NULL::text, NULL::bigint, NULL::timestamptz;
                    RETURN;
                END IF;

                SELECT f.decision_status, f.revision, f.decision_id, f.reviewer_account_id, f.decided_at_utc
                  INTO v_current_status, v_current_revision, v_current_decision_id, v_current_reviewer_id, v_current_decided_at
                  FROM andril_moderation.ai_safety_flags f
                 WHERE f.flag_id = in_flag_id
                   AND f.module = in_module
                   FOR UPDATE;

                IF NOT FOUND THEN
                    RETURN QUERY SELECT 'NotFound'::text, in_flag_id, NULL::text, NULL::bigint, NULL::timestamptz;
                    RETURN;
                END IF;

                -- Safe idempotent replay when exact same decisionId, reviewer, and status already committed.
                IF v_current_decision_id = in_decision_id
                   AND v_current_reviewer_id = in_reviewer_account_id
                   AND v_current_status = in_decision_status THEN
                    RETURN QUERY SELECT 'Decided'::text, in_flag_id, v_current_status::text, v_current_revision, v_current_decided_at;
                    RETURN;
                END IF;

                IF v_current_status <> 'PendingHumanReview'
                   OR (in_expected_revision IS NOT NULL AND v_current_revision <> in_expected_revision) THEN
                    RETURN QUERY SELECT 'Conflict'::text, in_flag_id, v_current_status::text, v_current_revision, v_current_decided_at;
                    RETURN;
                END IF;

                v_new_revision := v_current_revision + 1;

                UPDATE andril_moderation.ai_safety_flags f
                   SET decision_status = in_decision_status,
                       reviewer_account_id = in_reviewer_account_id,
                       decision_id = in_decision_id,
                       decided_at_utc = in_decided_at,
                       revision = v_new_revision
                 WHERE f.flag_id = in_flag_id
                   AND f.module = in_module
                   AND f.revision = v_current_revision;

                INSERT INTO andril_moderation.ai_safety_flag_audit(
                    audit_id, flag_id, module, decision_id, reviewer_account_id,
                    previous_status, new_status, previous_revision, new_revision, decided_at_utc)
                VALUES (
                    md5(in_flag_id::text || ':' || in_decision_id::text || ':' || v_new_revision::text)::uuid,
                    in_flag_id, in_module, in_decision_id, in_reviewer_account_id,
                    v_current_status, in_decision_status, v_current_revision, v_new_revision, in_decided_at);

                RETURN QUERY SELECT 'Decided'::text, in_flag_id, in_decision_status, v_new_revision, in_decided_at;
            END;
            $$;
            REVOKE ALL ON FUNCTION andril_moderation.decide_ai_safety_flag_v2(uuid,uuid,text,uuid,text,bigint,timestamptz) FROM PUBLIC;

            CREATE OR REPLACE FUNCTION andril_moderation.list_ai_safety_flags(
                in_reviewer_account_id uuid,
                in_module text,
                in_limit integer)
                RETURNS TABLE(
                    flag_id uuid,
                    module text,
                    stage integer,
                    content_digest text,
                    evidence_revision uuid,
                    revision bigint,
                    decision_status text,
                    created_at_utc timestamptz)
                LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE
                v_authorized boolean;
                v_bound integer;
            BEGIN
                IF in_reviewer_account_id IS NULL
                   OR in_reviewer_account_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR in_module NOT IN ('learning', 'hobbies', 'social') THEN
                    RETURN;
                END IF;

                SELECT ar.is_authorized INTO v_authorized
                  FROM andril_moderation.authorize_reviewer(
                      in_reviewer_account_id, in_module, '00000000-0000-0000-0000-000000000000'::uuid, 1) ar
                 LIMIT 1;

                IF NOT coalesce(v_authorized, false) THEN
                    RETURN;
                END IF;

                v_bound := greatest(1, least(coalesce(in_limit, 20), 50));

                RETURN QUERY
                SELECT f.flag_id,
                       f.module::text,
                       f.stage,
                       f.content_digest::text,
                       f.evidence_revision,
                       f.revision,
                       f.decision_status::text,
                       f.created_at_utc
                  FROM andril_moderation.ai_safety_flags f
                 WHERE f.module = in_module
                   AND f.decision_status = 'PendingHumanReview'
                 ORDER BY f.created_at_utc ASC, f.flag_id ASC
                 LIMIT v_bound;
            END;
            $$;
            REVOKE ALL ON FUNCTION andril_moderation.list_ai_safety_flags(uuid,text,integer) FROM PUBLIC;

            CREATE OR REPLACE FUNCTION andril_moderation.get_ai_safety_flag(
                in_reviewer_account_id uuid,
                in_flag_id uuid,
                in_module text)
                RETURNS TABLE(
                    outcome text,
                    flag_id uuid,
                    module text,
                    stage integer,
                    content_digest text,
                    evidence_revision uuid,
                    revision bigint,
                    decision_status text,
                    decision_id uuid,
                    decided_at_utc timestamptz,
                    created_at_utc timestamptz)
                LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE
                v_authorized boolean;
            BEGIN
                IF in_reviewer_account_id IS NULL
                   OR in_reviewer_account_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR in_flag_id IS NULL
                   OR in_flag_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR in_module NOT IN ('learning', 'hobbies', 'social') THEN
                    RETURN QUERY SELECT 'InvalidRequest'::text, NULL::uuid, NULL::text, NULL::integer, NULL::text, NULL::uuid, NULL::bigint, NULL::text, NULL::uuid, NULL::timestamptz, NULL::timestamptz;
                    RETURN;
                END IF;

                SELECT ar.is_authorized INTO v_authorized
                  FROM andril_moderation.authorize_reviewer(in_reviewer_account_id, in_module, in_flag_id, 1) ar
                 LIMIT 1;

                IF NOT coalesce(v_authorized, false) THEN
                    RETURN QUERY SELECT 'ReviewerUnauthorized'::text, NULL::uuid, NULL::text, NULL::integer, NULL::text, NULL::uuid, NULL::bigint, NULL::text, NULL::uuid, NULL::timestamptz, NULL::timestamptz;
                    RETURN;
                END IF;

                RETURN QUERY
                SELECT 'Found'::text,
                       f.flag_id,
                       f.module::text,
                       f.stage,
                       f.content_digest::text,
                       f.evidence_revision,
                       f.revision,
                       f.decision_status::text,
                       f.decision_id,
                       f.decided_at_utc,
                       f.created_at_utc
                  FROM andril_moderation.ai_safety_flags f
                 WHERE f.flag_id = in_flag_id
                   AND f.module = in_module;

                IF NOT FOUND THEN
                    RETURN QUERY SELECT 'NotFound'::text, NULL::uuid, NULL::text, NULL::integer, NULL::text, NULL::uuid, NULL::bigint, NULL::text, NULL::uuid, NULL::timestamptz, NULL::timestamptz;
                END IF;
            END;
            $$;
            REVOKE ALL ON FUNCTION andril_moderation.get_ai_safety_flag(uuid,uuid,text) FROM PUBLIC;

            CREATE OR REPLACE FUNCTION andril_moderation.decide_ai_safety_flag(
                in_flag_id uuid,
                in_reviewer_account_id uuid,
                in_module text,
                in_decision_id uuid,
                in_decision_status text,
                in_decided_at timestamptz)
                RETURNS TABLE(outcome text, flag_id uuid, decision_status text)
                LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog AS $$
                SELECT d.outcome, d.flag_id, d.decision_status
                  FROM andril_moderation.decide_ai_safety_flag_v2(
                    in_flag_id, in_reviewer_account_id, in_module, in_decision_id, in_decision_status, NULL::bigint, in_decided_at) d;
            $$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_moderation.get_ai_safety_flag(uuid,uuid,text);
            DROP FUNCTION IF EXISTS andril_moderation.list_ai_safety_flags(uuid,text,integer);
            -- Restore the pre-AD15 implementation before removing the v2 function it otherwise depends on.
            CREATE OR REPLACE FUNCTION andril_moderation.decide_ai_safety_flag(
                in_flag_id uuid,
                in_reviewer_account_id uuid,
                in_module text,
                in_decision_id uuid,
                in_decision_status text,
                in_decided_at timestamptz)
                RETURNS TABLE(outcome text, flag_id uuid, decision_status text)
                LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE
                v_authorized boolean;
            BEGIN
                IF in_flag_id IS NULL OR in_reviewer_account_id IS NULL OR in_decision_id IS NULL
                   OR in_module NOT IN ('learning', 'hobbies', 'social')
                   OR in_decision_status NOT IN ('Cleared', 'ContentRemoved', 'AccountRestricted', 'Escalated')
                   OR in_decided_at IS NULL OR NOT isfinite(in_decided_at) THEN
                    RETURN QUERY SELECT 'InvalidRequest'::text, in_flag_id, NULL::text;
                    RETURN;
                END IF;

                SELECT ar.is_authorized INTO v_authorized
                  FROM andril_moderation.authorize_reviewer(in_reviewer_account_id, in_module, in_flag_id, 4) ar
                 LIMIT 1;

                IF NOT coalesce(v_authorized, false) THEN
                    RETURN QUERY SELECT 'ReviewerUnauthorized'::text, in_flag_id, NULL::text;
                    RETURN;
                END IF;

                UPDATE andril_moderation.ai_safety_flags f
                   SET decision_status = in_decision_status,
                       reviewer_account_id = in_reviewer_account_id,
                       decision_id = in_decision_id,
                       decided_at_utc = in_decided_at
                 WHERE f.flag_id = in_flag_id
                   AND f.module = in_module
                   AND f.decision_status = 'PendingHumanReview';

                IF NOT FOUND THEN
                    RETURN QUERY SELECT 'Conflict'::text, in_flag_id, NULL::text;
                    RETURN;
                END IF;

                RETURN QUERY SELECT 'Decided'::text, in_flag_id, in_decision_status;
            END;
            $$;
            REVOKE ALL ON FUNCTION andril_moderation.decide_ai_safety_flag(uuid,uuid,text,uuid,text,timestamptz) FROM PUBLIC;

            DROP FUNCTION IF EXISTS andril_moderation.decide_ai_safety_flag_v2(uuid,uuid,text,uuid,text,bigint,timestamptz);
            DROP TABLE IF EXISTS andril_moderation.ai_safety_flag_audit;
            ALTER TABLE andril_moderation.ai_safety_flags DROP COLUMN IF EXISTS revision;
            """);
    }
}
