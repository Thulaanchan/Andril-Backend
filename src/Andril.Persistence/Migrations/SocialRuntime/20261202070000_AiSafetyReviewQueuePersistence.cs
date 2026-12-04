using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

/// <summary>
/// Persisted AI safety flag queue, idempotent review acknowledgements, minimized case
/// read helpers, and M2-reviewer human-decision enforcement (`B04-T08`, `B04-T10`).
/// Leaves table DML revoked from PUBLIC and binds major sanctions to M2 human reviewers.
/// </summary>
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261202070000_AiSafetyReviewQueuePersistence")]
public partial class AiSafetyReviewQueuePersistence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE andril_moderation.ai_safety_flags (
                flag_id uuid PRIMARY KEY CHECK (flag_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                actor_account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                conversation_id uuid NOT NULL CHECK (conversation_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                message_id uuid NOT NULL CHECK (message_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                module varchar(16) NOT NULL CHECK (module IN ('learning', 'hobbies', 'social')),
                stage integer NOT NULL CHECK (stage IN (1, 2)),
                content_digest varchar(128) NOT NULL CHECK (length(btrim(content_digest)) > 0),
                evidence_revision uuid NOT NULL CHECK (evidence_revision <> '00000000-0000-0000-0000-000000000000'::uuid),
                validated boolean NOT NULL DEFAULT false,
                serious_routing_policy_verified boolean NOT NULL DEFAULT false,
                purpose_approved boolean NOT NULL DEFAULT false,
                evidence_handling_permission_verified boolean NOT NULL DEFAULT false,
                lifecycle_permits boolean NOT NULL DEFAULT true,
                decision_status varchar(24) NOT NULL DEFAULT 'PendingHumanReview'
                    CHECK (decision_status IN ('PendingHumanReview', 'Cleared', 'ContentRemoved', 'AccountRestricted', 'Escalated')),
                reviewer_account_id uuid NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                decision_id uuid NULL,
                decided_at_utc timestamptz NULL CHECK (decided_at_utc IS NULL OR isfinite(decided_at_utc)),
                created_at_utc timestamptz NOT NULL CHECK (isfinite(created_at_utc))
            );

            CREATE TABLE andril_moderation.ai_safety_review_receipts (
                receipt_id uuid PRIMARY KEY CHECK (receipt_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                request_id uuid NOT NULL UNIQUE CHECK (request_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                trigger_id uuid NOT NULL UNIQUE CHECK (trigger_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                flag_id uuid NULL REFERENCES andril_moderation.ai_safety_flags(flag_id) ON DELETE RESTRICT,
                origin integer NOT NULL CHECK (origin IN (1, 2)),
                actor_account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                conversation_id uuid NOT NULL CHECK (conversation_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                message_id uuid NOT NULL CHECK (message_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                module varchar(16) NOT NULL CHECK (module IN ('learning', 'hobbies', 'social')),
                status varchar(24) NOT NULL CHECK (status IN ('Accepted', 'Queued', 'Denied')),
                recorded_at_utc timestamptz NOT NULL CHECK (isfinite(recorded_at_utc))
            );

            DO $$
            DECLARE tbl text;
            BEGIN
                FOREACH tbl IN ARRAY ARRAY['ai_safety_flags', 'ai_safety_review_receipts']
                LOOP
                    EXECUTE format('REVOKE ALL ON andril_moderation.%I FROM PUBLIC', tbl);
                    EXECUTE format('ALTER TABLE andril_moderation.%I ENABLE ROW LEVEL SECURITY', tbl);
                    EXECUTE format('ALTER TABLE andril_moderation.%I FORCE ROW LEVEL SECURITY', tbl);
                    EXECUTE format('CREATE POLICY moderation_authority_owner ON andril_moderation.%I TO CURRENT_USER USING (true) WITH CHECK (true)', tbl);
                END LOOP;
            END;
            $$;

            CREATE FUNCTION andril_moderation.submit_ai_user_report(
                in_receipt_id uuid,
                in_request_id uuid,
                in_actor_account_id uuid,
                in_conversation_id uuid,
                in_message_id uuid,
                in_module text,
                in_now timestamptz)
                RETURNS TABLE(outcome text, receipt_id uuid)
                LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE
                v_existing_receipt uuid;
            BEGIN
                IF in_receipt_id IS NULL OR in_request_id IS NULL OR in_actor_account_id IS NULL
                   OR in_conversation_id IS NULL OR in_message_id IS NULL
                   OR in_module NOT IN ('learning', 'hobbies', 'social')
                   OR in_now IS NULL OR NOT isfinite(in_now) THEN
                    RETURN QUERY SELECT 'Denied'::text, NULL::uuid;
                    RETURN;
                END IF;

                SELECT r.receipt_id INTO v_existing_receipt
                  FROM andril_moderation.ai_safety_review_receipts r
                 WHERE r.request_id = in_request_id OR r.trigger_id = in_request_id
                 LIMIT 1;
                IF FOUND THEN
                    RETURN QUERY SELECT 'Accepted'::text, v_existing_receipt;
                    RETURN;
                END IF;

                INSERT INTO andril_moderation.ai_safety_review_receipts(
                    receipt_id, request_id, trigger_id, flag_id, origin,
                    actor_account_id, conversation_id, message_id, module, status, recorded_at_utc)
                VALUES (
                    in_receipt_id, in_request_id, in_request_id, NULL, 1,
                    in_actor_account_id, in_conversation_id, in_message_id, in_module, 'Accepted', in_now);

                RETURN QUERY SELECT 'Accepted'::text, in_receipt_id;
            END;
            $$;
            REVOKE ALL ON FUNCTION andril_moderation.submit_ai_user_report(uuid,uuid,uuid,uuid,uuid,text,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_moderation.route_ai_safety_flag(
                in_receipt_id uuid,
                in_request_id uuid,
                in_flag_id uuid,
                in_actor_account_id uuid,
                in_conversation_id uuid,
                in_message_id uuid,
                in_module text,
                in_now timestamptz)
                RETURNS TABLE(outcome text, receipt_id uuid)
                LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE
                v_existing_receipt uuid;
                v_flag_ok boolean;
            BEGIN
                IF in_receipt_id IS NULL OR in_request_id IS NULL OR in_flag_id IS NULL
                   OR in_actor_account_id IS NULL OR in_conversation_id IS NULL OR in_message_id IS NULL
                   OR in_module NOT IN ('learning', 'hobbies', 'social')
                   OR in_now IS NULL OR NOT isfinite(in_now) THEN
                    RETURN QUERY SELECT 'Denied'::text, NULL::uuid;
                    RETURN;
                END IF;

                SELECT (f.validated AND f.serious_routing_policy_verified AND f.purpose_approved
                        AND f.evidence_handling_permission_verified AND f.lifecycle_permits)
                  INTO v_flag_ok
                  FROM andril_moderation.ai_safety_flags f
                 WHERE f.flag_id = in_flag_id
                   AND f.actor_account_id = in_actor_account_id
                   AND f.conversation_id = in_conversation_id
                   AND f.message_id = in_message_id
                   AND f.module = in_module;

                IF NOT coalesce(v_flag_ok, false) THEN
                    RETURN QUERY SELECT 'PolicyUnavailable'::text, NULL::uuid;
                    RETURN;
                END IF;

                SELECT r.receipt_id INTO v_existing_receipt
                  FROM andril_moderation.ai_safety_review_receipts r
                 WHERE r.trigger_id = in_flag_id OR r.request_id = in_request_id
                 LIMIT 1;
                IF FOUND THEN
                    RETURN QUERY SELECT 'Queued'::text, v_existing_receipt;
                    RETURN;
                END IF;

                INSERT INTO andril_moderation.ai_safety_review_receipts(
                    receipt_id, request_id, trigger_id, flag_id, origin,
                    actor_account_id, conversation_id, message_id, module, status, recorded_at_utc)
                VALUES (
                    in_receipt_id, in_request_id, in_flag_id, in_flag_id, 2,
                    in_actor_account_id, in_conversation_id, in_message_id, in_module, 'Queued', in_now);

                RETURN QUERY SELECT 'Queued'::text, in_receipt_id;
            END;
            $$;
            REVOKE ALL ON FUNCTION andril_moderation.route_ai_safety_flag(uuid,uuid,uuid,uuid,uuid,uuid,text,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_moderation.validate_ai_safety_flag(
                in_flag_id uuid,
                in_actor_account_id uuid,
                in_conversation_id uuid,
                in_message_id uuid,
                in_module text)
                RETURNS TABLE(
                    flag_id uuid,
                    evidence_revision uuid,
                    validated boolean,
                    serious_routing_policy_verified boolean,
                    purpose_approved boolean,
                    evidence_handling_permission_verified boolean,
                    lifecycle_permits boolean)
                LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                SELECT f.flag_id,
                       f.evidence_revision,
                       f.validated,
                       f.serious_routing_policy_verified,
                       f.purpose_approved,
                       f.evidence_handling_permission_verified,
                       f.lifecycle_permits
                  FROM andril_moderation.ai_safety_flags f
                 WHERE f.flag_id = in_flag_id
                   AND f.actor_account_id = in_actor_account_id
                   AND f.conversation_id = in_conversation_id
                   AND f.message_id = in_message_id
                   AND f.module = in_module
            $$;
            REVOKE ALL ON FUNCTION andril_moderation.validate_ai_safety_flag(uuid,uuid,uuid,uuid,text) FROM PUBLIC;

            CREATE FUNCTION andril_moderation.decide_ai_safety_flag(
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
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_moderation.decide_ai_safety_flag(uuid,uuid,text,uuid,text,timestamptz);
            DROP FUNCTION IF EXISTS andril_moderation.validate_ai_safety_flag(uuid,uuid,uuid,uuid,text);
            DROP FUNCTION IF EXISTS andril_moderation.route_ai_safety_flag(uuid,uuid,uuid,uuid,uuid,uuid,text,timestamptz);
            DROP FUNCTION IF EXISTS andril_moderation.submit_ai_user_report(uuid,uuid,uuid,uuid,uuid,text,timestamptz);
            DROP TABLE IF EXISTS andril_moderation.ai_safety_review_receipts;
            DROP TABLE IF EXISTS andril_moderation.ai_safety_flags;
            """);
    }
}
