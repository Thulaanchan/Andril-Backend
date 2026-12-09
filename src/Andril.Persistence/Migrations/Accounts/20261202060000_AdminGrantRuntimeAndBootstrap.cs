using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Accounts;

/// <summary>
/// Atomic, restricted-role executable SECURITY DEFINER functions for canonical
/// Admin grant/revoke mutations, one-time first-operator bootstrap, and audit reads (`B04-T01..T05`).
/// Leaves table-level DML revoked from PUBLIC and runtime roles; explicit EXECUTE grants
/// are required for any reviewed runtime role.
/// </summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261202060000_AdminGrantRuntimeAndBootstrap")]
public sealed class AdminGrantRuntimeAndBootstrap : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION andril_identity.admin_apply_grant_change(
                p_request_key uuid,
                p_operator_subject uuid,
                p_target_subject uuid,
                p_permission text,
                p_scope text,
                p_kind text,
                p_intent_hash text,
                p_now timestamptz,
                p_expires_at timestamptz)
            RETURNS TABLE(outcome text, resulting_revision bigint)
            LANGUAGE plpgsql SECURITY DEFINER
            SET search_path = pg_catalog
            AS $fn$
            DECLARE
                v_existing_intent text;
                v_existing_revision bigint;
                v_required_operator_perm text;
                v_revision bigint;
            BEGIN
                IF p_request_key IS NULL OR p_request_key = '00000000-0000-0000-0000-000000000000'::uuid
                   OR p_operator_subject IS NULL OR p_operator_subject = '00000000-0000-0000-0000-000000000000'::uuid
                   OR p_target_subject IS NULL OR p_target_subject = '00000000-0000-0000-0000-000000000000'::uuid
                   OR p_permission IS NULL OR p_scope IS NULL OR p_kind NOT IN ('Grant', 'Revoke')
                   OR p_intent_hash IS NULL OR p_intent_hash COLLATE "C" !~ '^[0-9A-F]{64}$'
                   OR p_now IS NULL OR NOT isfinite(p_now) THEN
                    RETURN QUERY SELECT 'Denied:Params'::text, 0::bigint;
                    RETURN;
                END IF;

                IF p_kind = 'Grant' AND (p_expires_at IS NULL OR NOT isfinite(p_expires_at) OR p_expires_at <= p_now) THEN
                    RETURN QUERY SELECT 'Denied:GrantExpiry'::text, 0::bigint;
                    RETURN;
                END IF;

                IF p_kind = 'Revoke' AND p_expires_at IS NOT NULL THEN
                    RETURN QUERY SELECT 'Denied:RevokeExpiry'::text, 0::bigint;
                    RETURN;
                END IF;

                IF p_kind = 'Grant' AND p_target_subject = p_operator_subject THEN
                    RETURN QUERY SELECT 'Denied:SelfGrant'::text, 0::bigint;
                    RETURN;
                END IF;

                LOCK TABLE andril_identity.admin_permission_grants IN SHARE ROW EXCLUSIVE MODE;

                SELECT a.intent_hash, a.resulting_revision
                  INTO v_existing_intent, v_existing_revision
                  FROM andril_identity.admin_permission_grant_audit a
                 WHERE a.request_key = p_request_key;

                IF FOUND THEN
                    IF v_existing_intent = p_intent_hash COLLATE "C" THEN
                        RETURN QUERY SELECT 'Replayed'::text, v_existing_revision;
                    ELSE
                        RETURN QUERY SELECT 'Conflict'::text, 0::bigint;
                    END IF;
                    RETURN;
                END IF;

                v_required_operator_perm := CASE WHEN p_kind = 'Grant' THEN 'admin.grant.issue' ELSE 'admin.grant.revoke' END;

                IF NOT andril_identity.admin_permission_current(p_operator_subject, v_required_operator_perm, p_scope) THEN
                    RETURN QUERY SELECT 'Denied:OperatorPerm'::text, 0::bigint;
                    RETURN;
                END IF;

                IF NOT EXISTS (
                    SELECT 1
                      FROM andril_identity.accounts t
                      JOIN andril_identity.account_owner_states ts ON ts.account_id = t.id
                     WHERE t.supabase_user_id = p_target_subject
                       AND ts.state = 'Active'
                ) THEN
                    RETURN QUERY SELECT 'Denied:TargetState'::text, 0::bigint;
                    RETURN;
                END IF;

                IF p_kind = 'Grant' THEN
                    INSERT INTO andril_identity.admin_permission_grants(
                        subject_id, permission, module_scope, active, revision,
                        granted_at_utc, expires_at_utc, revoked_at_utc)
                    VALUES (
                        p_target_subject, p_permission, p_scope, true, 1,
                        p_now, p_expires_at, NULL)
                    ON CONFLICT (subject_id, permission, module_scope)
                    DO UPDATE SET
                        active = true,
                        revision = andril_identity.admin_permission_grants.revision + 1,
                        granted_at_utc = EXCLUDED.granted_at_utc,
                        expires_at_utc = EXCLUDED.expires_at_utc,
                        revoked_at_utc = NULL
                    RETURNING andril_identity.admin_permission_grants.revision INTO v_revision;
                ELSE
                    UPDATE andril_identity.admin_permission_grants
                       SET active = false,
                           revoked_at_utc = p_now,
                           revision = andril_identity.admin_permission_grants.revision + 1
                     WHERE subject_id = p_target_subject
                       AND permission = p_permission COLLATE "C"
                       AND module_scope = p_scope COLLATE "C"
                       AND active
                       AND revoked_at_utc IS NULL
                    RETURNING andril_identity.admin_permission_grants.revision INTO v_revision;

                    IF NOT FOUND THEN
                        RETURN QUERY SELECT 'Denied:RevokeNotFound'::text, 0::bigint;
                        RETURN;
                    END IF;
                END IF;

                INSERT INTO andril_identity.admin_permission_grant_audit(
                    request_key, subject_id, operator_subject_id, permission, module_scope,
                    operation, intent_hash, resulting_revision, recorded_at_utc)
                VALUES (
                    p_request_key, p_target_subject, p_operator_subject, p_permission, p_scope,
                    p_kind, p_intent_hash, v_revision, p_now);

                RETURN QUERY SELECT 'Applied'::text, v_revision;
            END
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.admin_apply_grant_change(uuid,uuid,uuid,text,text,text,text,timestamptz,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_identity.admin_bootstrap_first_operator(
                p_request_key uuid,
                p_target_subject uuid,
                p_intent_hash text,
                p_now timestamptz,
                p_expires_at timestamptz)
            RETURNS TABLE(outcome text, resulting_revision bigint)
            LANGUAGE plpgsql SECURITY DEFINER
            SET search_path = pg_catalog
            AS $fn$
            DECLARE
                v_existing_intent text;
                v_existing_revision bigint;
                v_revision bigint;
            BEGIN
                IF p_request_key IS NULL OR p_request_key = '00000000-0000-0000-0000-000000000000'::uuid
                   OR p_target_subject IS NULL OR p_target_subject = '00000000-0000-0000-0000-000000000000'::uuid
                   OR p_intent_hash IS NULL OR p_intent_hash COLLATE "C" !~ '^[0-9A-F]{64}$'
                   OR p_now IS NULL OR NOT isfinite(p_now)
                   OR p_expires_at IS NULL OR NOT isfinite(p_expires_at) OR p_expires_at <= p_now THEN
                    RETURN QUERY SELECT 'Denied'::text, 0::bigint;
                    RETURN;
                END IF;

                LOCK TABLE andril_identity.admin_permission_grants IN SHARE ROW EXCLUSIVE MODE;

                SELECT a.intent_hash, a.resulting_revision
                  INTO v_existing_intent, v_existing_revision
                  FROM andril_identity.admin_permission_grant_audit a
                 WHERE a.request_key = p_request_key;

                IF FOUND THEN
                    IF v_existing_intent = p_intent_hash COLLATE "C" THEN
                        RETURN QUERY SELECT 'Replayed'::text, v_existing_revision;
                    ELSE
                        RETURN QUERY SELECT 'Conflict'::text, 0::bigint;
                    END IF;
                    RETURN;
                END IF;

                IF EXISTS (
                    SELECT 1
                      FROM andril_identity.admin_permission_grants g
                     WHERE g.permission = 'admin.grant.issue' COLLATE "C"
                       AND g.module_scope = '' COLLATE "C"
                       AND g.active
                       AND g.revoked_at_utc IS NULL
                       AND g.expires_at_utc > p_now
                ) THEN
                    RETURN QUERY SELECT 'Conflict'::text, 0::bigint;
                    RETURN;
                END IF;

                IF NOT EXISTS (
                    SELECT 1
                      FROM andril_identity.accounts t
                      JOIN andril_identity.account_owner_states ts ON ts.account_id = t.id
                     WHERE t.supabase_user_id = p_target_subject
                       AND ts.state = 'Active'
                ) THEN
                    RETURN QUERY SELECT 'Denied'::text, 0::bigint;
                    RETURN;
                END IF;

                INSERT INTO andril_identity.admin_permission_grants(
                    subject_id, permission, module_scope, active, revision,
                    granted_at_utc, expires_at_utc, revoked_at_utc)
                VALUES (
                    p_target_subject, 'admin.grant.issue', '', true, 1,
                    p_now, p_expires_at, NULL)
                ON CONFLICT (subject_id, permission, module_scope)
                DO UPDATE SET
                    active = true,
                    revision = andril_identity.admin_permission_grants.revision + 1,
                    granted_at_utc = EXCLUDED.granted_at_utc,
                    expires_at_utc = EXCLUDED.expires_at_utc,
                    revoked_at_utc = NULL
                RETURNING revision INTO v_revision;

                INSERT INTO andril_identity.admin_permission_grant_audit(
                    request_key, subject_id, operator_subject_id, permission, module_scope,
                    operation, intent_hash, resulting_revision, recorded_at_utc)
                VALUES (
                    p_request_key, p_target_subject, p_target_subject, 'admin.grant.issue', '',
                    'Grant', p_intent_hash, v_revision, p_now);

                RETURN QUERY SELECT 'Applied'::text, v_revision;
            END
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.admin_bootstrap_first_operator(uuid,uuid,text,timestamptz,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_identity.admin_list_grant_audit(
                p_operator_subject uuid,
                p_limit integer)
            RETURNS TABLE(
                request_key uuid,
                subject_id uuid,
                operator_subject_id uuid,
                permission varchar,
                module_scope varchar,
                operation varchar,
                intent_hash varchar,
                resulting_revision bigint,
                recorded_at_utc timestamptz)
            LANGUAGE sql STABLE SECURITY DEFINER
            SET search_path = pg_catalog
            AS $fn$
                SELECT a.request_key, a.subject_id, a.operator_subject_id, a.permission,
                       a.module_scope, a.operation, a.intent_hash, a.resulting_revision, a.recorded_at_utc
                  FROM andril_identity.admin_permission_grant_audit a
                 WHERE andril_identity.admin_permission_current(p_operator_subject, 'admin.audit.read', '')
                 ORDER BY a.recorded_at_utc DESC, a.request_key DESC
                 LIMIT GREATEST(1, LEAST(COALESCE(p_limit, 50), 100))
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.admin_list_grant_audit(uuid,integer) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_identity.admin_list_grant_audit(uuid,integer);
            DROP FUNCTION IF EXISTS andril_identity.admin_bootstrap_first_operator(uuid,uuid,text,timestamptz,timestamptz);
            DROP FUNCTION IF EXISTS andril_identity.admin_apply_grant_change(uuid,uuid,uuid,text,text,text,text,timestamptz,timestamptz);
            """);
    }
}
