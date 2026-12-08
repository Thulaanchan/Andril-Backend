using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Accounts;

/// <summary>Bind each Admin standing check to its own existing FORCE RLS owner scope.</summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261208090000_AdminGrantOwnerScopes")]
public sealed class AdminGrantOwnerScopes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION andril_identity.admin_active_subject(p_subject uuid)
            RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY INVOKER
            SET search_path = pg_catalog
            AS $fn$
            DECLARE
                v_account uuid;
                v_subject_before text := coalesce(current_setting('andril.subject', true), '');
                v_account_before text := coalesce(current_setting('andril.account', true), '');
                v_active boolean := false;
            BEGIN
                IF p_subject IS NULL OR p_subject = '00000000-0000-0000-0000-000000000000'::uuid THEN
                    RETURN false;
                END IF;
                PERFORM set_config('andril.subject', p_subject::text, true);
                SELECT a.id INTO v_account FROM andril_identity.accounts a WHERE a.supabase_user_id = p_subject;
                IF v_account IS NOT NULL THEN
                    PERFORM set_config('andril.account', v_account::text, true);
                    SELECT EXISTS (SELECT 1 FROM andril_identity.account_owner_states s
                                   WHERE s.account_id = v_account AND s.state = 'Active') INTO v_active;
                END IF;
                PERFORM set_config('andril.account', v_account_before, true);
                PERFORM set_config('andril.subject', v_subject_before, true);
                RETURN v_active;
            END
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.admin_active_subject(uuid) FROM PUBLIC;
            """);
        migrationBuilder.Sql(PermissionSql(true));
        migrationBuilder.Sql(MutationSql(true));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(MutationSql(false));
        migrationBuilder.Sql(PermissionSql(false));
        migrationBuilder.Sql("DROP FUNCTION andril_identity.admin_active_subject(uuid);");
    }

    // CREATE OR REPLACE preserves the deployed owners and EXECUTE ACLs.
    private static string PermissionSql(bool scoped)
    {
        var ownerJoin = scoped ? "" : """
            JOIN andril_identity.accounts a ON a.supabase_user_id = g.subject_id
                      JOIN andril_identity.account_owner_states st ON st.account_id = a.id
            """;
        var activeOwner = scoped ? "andril_identity.admin_active_subject(p_subject)" : "st.state = 'Active'";
        var volatility = scoped ? "VOLATILE" : "STABLE";
        return $$"""
            CREATE OR REPLACE FUNCTION andril_identity.admin_permission_current(
                p_subject uuid, p_permission text, p_scope text)
            RETURNS boolean
            LANGUAGE sql {{volatility}} SECURITY DEFINER
            SET search_path = pg_catalog
            AS $fn$
                SELECT p_subject IS NOT NULL AND p_subject <> '00000000-0000-0000-0000-000000000000'::uuid
                  AND p_permission IS NOT NULL AND p_scope IS NOT NULL
                  AND EXISTS (
                    SELECT 1
                      FROM andril_identity.admin_permission_grants g
                      {{ownerJoin}}
                     WHERE g.subject_id = p_subject
                       AND g.permission = p_permission COLLATE "C"
                       AND g.module_scope = p_scope COLLATE "C"
                       AND g.active AND g.revoked_at_utc IS NULL
                       AND g.expires_at_utc > transaction_timestamp()
                       AND {{activeOwner}}
                   )
            $fn$;
            """;
    }

    private static string MutationSql(bool scoped)
    {
        var targetActive = scoped ? "andril_identity.admin_active_subject(p_target_subject)" : """
            EXISTS (
                    SELECT 1
                      FROM andril_identity.accounts t
                      JOIN andril_identity.account_owner_states ts ON ts.account_id = t.id
                     WHERE t.supabase_user_id = p_target_subject
                       AND ts.state = 'Active'
                )
            """;
        return $$"""
            CREATE OR REPLACE FUNCTION andril_identity.admin_apply_grant_change(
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

                IF NOT {{targetActive}} THEN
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
            """;
    }
}
