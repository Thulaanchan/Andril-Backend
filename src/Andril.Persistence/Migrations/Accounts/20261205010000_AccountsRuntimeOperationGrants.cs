using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Accounts;

/// <summary>
/// Adds an issuer-only, backend-bound authority check to the six Accounts tables
/// currently granted to the shared runtime login. Custom GUCs are selectors only.
/// The guard is restrictive so pre-existing permissive policies cannot override it.
/// </summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261205010000_AccountsRuntimeOperationGrants")]
public sealed class AccountsRuntimeOperationGrants : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_identity");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE andril_identity.runtime_operation_grants (
            token uuid PRIMARY KEY,
            subject_id uuid NOT NULL,
            module text NULL CHECK (module IS NULL OR module IN ('learning','hobbies','social')),
            backend_pid integer NOT NULL CHECK (backend_pid > 0),
            transaction_id bigint NULL CHECK (transaction_id IS NULL OR transaction_id > 0),
            expires_at timestamptz NOT NULL,
            issued_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE INDEX ix_identity_runtime_grants_expiry
            ON andril_identity.runtime_operation_grants(expires_at);
        REVOKE ALL ON andril_identity.runtime_operation_grants FROM PUBLIC;
        ALTER TABLE andril_identity.runtime_operation_grants ENABLE ROW LEVEL SECURITY;

        CREATE FUNCTION andril_identity.issue_runtime_operation_grant(
            p_subject uuid, p_module text, p_backend_pid integer, p_transaction_id bigint)
        RETURNS uuid LANGUAGE plpgsql VOLATILE SECURITY DEFINER
        SET search_path = pg_catalog AS $fn$
        DECLARE v_token uuid;
        BEGIN
            -- EXECUTE is provisioned only to a dedicated login with no table grants.
            IF session_user <> 'andril_accounts_grant_issuer'
               OR p_subject IS NULL OR p_subject = '00000000-0000-0000-0000-000000000000'::uuid
               OR (p_module IS NOT NULL AND p_module NOT IN ('learning','hobbies','social'))
               OR p_backend_pid IS NULL OR p_backend_pid < 1
               OR (p_transaction_id IS NOT NULL AND p_transaction_id < 1) THEN
                RETURN NULL;
            END IF;
            DELETE FROM andril_identity.runtime_operation_grants
             WHERE expires_at < clock_timestamp() - interval '1 minute';
            v_token := gen_random_uuid();
            INSERT INTO andril_identity.runtime_operation_grants
                (token,subject_id,module,backend_pid,transaction_id,expires_at)
            VALUES (v_token,p_subject,p_module,p_backend_pid,p_transaction_id,
                    clock_timestamp() + interval '15 seconds');
            RETURN v_token;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_identity.issue_runtime_operation_grant(uuid,text,integer,bigint)
            FROM PUBLIC;

        CREATE FUNCTION andril_identity.bind_runtime_operation_grant(
            p_token uuid, p_subject uuid, p_module text)
        RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER
        SET search_path = pg_catalog AS $fn$
        BEGIN
            IF session_user <> 'andril_accounts_runtime' OR p_token IS NULL
               OR p_subject IS NULL
               OR (p_module IS NOT NULL AND p_module NOT IN ('learning','hobbies','social'))
            THEN RETURN false; END IF;
            UPDATE andril_identity.runtime_operation_grants g
               SET transaction_id = txid_current(), module = p_module
             WHERE g.token = p_token AND g.subject_id = p_subject
               AND g.backend_pid = pg_backend_pid()
               AND (g.transaction_id IS NULL OR g.transaction_id = txid_current())
               AND g.expires_at > clock_timestamp();
            RETURN FOUND;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_identity.bind_runtime_operation_grant(uuid,uuid,text) FROM PUBLIC;

        CREATE FUNCTION andril_identity.runtime_grant_matches(
            p_subject uuid, p_module text DEFAULT NULL)
        RETURNS boolean LANGUAGE sql VOLATILE SECURITY DEFINER
        SET search_path = pg_catalog AS $fn$
            SELECT session_user = 'andril_accounts_runtime'
               AND EXISTS (
                   SELECT 1 FROM andril_identity.runtime_operation_grants g
                   WHERE g.token::text = current_setting('andril.accounts_grant',true)
                     AND g.subject_id = p_subject
                     AND g.backend_pid = pg_backend_pid()
                     AND (g.transaction_id IS NULL OR g.transaction_id = txid_current())
                     AND g.expires_at > clock_timestamp()
                     AND (p_module IS NULL OR g.module = p_module)
               )
        $fn$;
        REVOKE ALL ON FUNCTION andril_identity.runtime_grant_matches(uuid,text) FROM PUBLIC;

        CREATE FUNCTION andril_identity.runtime_account_grant_matches(
            p_account uuid, p_module text DEFAULT NULL)
        RETURNS boolean LANGUAGE sql VOLATILE SECURITY DEFINER
        SET search_path = pg_catalog AS $fn$
            SELECT EXISTS (
                SELECT 1 FROM andril_identity.accounts a
                WHERE a.id = p_account
                  AND andril_identity.runtime_grant_matches(a.supabase_user_id,p_module)
            )
        $fn$;
        REVOKE ALL ON FUNCTION andril_identity.runtime_account_grant_matches(uuid,text) FROM PUBLIC;

        DO $grants$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles
                       WHERE rolname = 'andril_accounts_runtime') THEN
                GRANT EXECUTE ON FUNCTION
                    andril_identity.runtime_grant_matches(uuid,text),
                    andril_identity.runtime_account_grant_matches(uuid,text),
                    andril_identity.bind_runtime_operation_grant(uuid,uuid,text)
                    TO andril_accounts_runtime;
            END IF;
        END $grants$;

        -- A scoped permissive policy serves fresh installations; the restrictive
        -- guard intersects every pre-existing permissive policy on upgrade.
        -- Other roles retain their prior policy result. No DELETE policy is added.
        CREATE POLICY accounts_runtime_bound_read ON andril_identity.accounts
            FOR SELECT TO andril_accounts_runtime USING (session_user = 'andril_accounts_runtime'
                AND andril_identity.runtime_grant_matches(supabase_user_id));
        CREATE POLICY accounts_runtime_bound_insert ON andril_identity.accounts
            FOR INSERT TO andril_accounts_runtime WITH CHECK (session_user = 'andril_accounts_runtime'
                AND andril_identity.runtime_grant_matches(supabase_user_id));
        -- SELECT FOR UPDATE must be allowed for account activation locks, while
        -- the runtime must not change account identity or timestamps directly.
        CREATE POLICY accounts_runtime_bound_lock ON andril_identity.accounts
            FOR UPDATE TO andril_accounts_runtime USING (session_user = 'andril_accounts_runtime'
                AND andril_identity.runtime_grant_matches(supabase_user_id))
            WITH CHECK (false);
        CREATE POLICY accounts_runtime_guard ON andril_identity.accounts
            AS RESTRICTIVE FOR ALL TO andril_accounts_runtime
            USING (session_user <> 'andril_accounts_runtime'
                OR andril_identity.runtime_grant_matches(supabase_user_id))
            WITH CHECK (session_user <> 'andril_accounts_runtime'
                OR andril_identity.runtime_grant_matches(supabase_user_id));

        DO $policies$
        DECLARE tbl text;
        BEGIN
            FOREACH tbl IN ARRAY ARRAY[
                'account_demographics','account_language_preferences',
                'account_policy_records','account_starter_memberships'] LOOP
                EXECUTE format('CREATE POLICY accounts_runtime_bound_read ON andril_identity.%I
                    FOR SELECT TO andril_accounts_runtime USING (session_user = ''andril_accounts_runtime''
                        AND andril_identity.runtime_account_grant_matches(account_id))',tbl);
                EXECUTE format('CREATE POLICY accounts_runtime_bound_insert ON andril_identity.%I
                    FOR INSERT TO andril_accounts_runtime WITH CHECK (session_user = ''andril_accounts_runtime''
                        AND andril_identity.runtime_account_grant_matches(account_id))',tbl);
                EXECUTE format('CREATE POLICY accounts_runtime_bound_update ON andril_identity.%I
                    FOR UPDATE TO andril_accounts_runtime USING (session_user = ''andril_accounts_runtime''
                        AND andril_identity.runtime_account_grant_matches(account_id))
                    WITH CHECK (session_user = ''andril_accounts_runtime''
                        AND andril_identity.runtime_account_grant_matches(account_id))',tbl);
                EXECUTE format('CREATE POLICY accounts_runtime_guard ON andril_identity.%I
                    AS RESTRICTIVE FOR ALL TO andril_accounts_runtime
                    USING (session_user <> ''andril_accounts_runtime''
                        OR andril_identity.runtime_account_grant_matches(account_id))
                    WITH CHECK (session_user <> ''andril_accounts_runtime''
                        OR andril_identity.runtime_account_grant_matches(account_id))',tbl);
            END LOOP;
        END $policies$;

        CREATE POLICY accounts_runtime_bound_read ON andril_identity.private_module_profiles
            FOR SELECT TO andril_accounts_runtime USING (session_user = 'andril_accounts_runtime'
                AND andril_identity.runtime_account_grant_matches(account_id,module));
        CREATE POLICY accounts_runtime_bound_insert ON andril_identity.private_module_profiles
            FOR INSERT TO andril_accounts_runtime WITH CHECK (session_user = 'andril_accounts_runtime'
                AND andril_identity.runtime_account_grant_matches(account_id,module));
        CREATE POLICY accounts_runtime_bound_update ON andril_identity.private_module_profiles
            FOR UPDATE TO andril_accounts_runtime USING (session_user = 'andril_accounts_runtime'
                AND andril_identity.runtime_account_grant_matches(account_id,module))
            WITH CHECK (session_user = 'andril_accounts_runtime'
                AND andril_identity.runtime_account_grant_matches(account_id,module));
        CREATE POLICY accounts_runtime_guard ON andril_identity.private_module_profiles
            AS RESTRICTIVE FOR ALL TO andril_accounts_runtime
            USING (session_user <> 'andril_accounts_runtime'
                OR andril_identity.runtime_account_grant_matches(account_id,module))
            WITH CHECK (session_user <> 'andril_accounts_runtime'
                OR andril_identity.runtime_account_grant_matches(account_id,module));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $guard$ BEGIN
            IF EXISTS (
                SELECT 1 FROM pg_catalog.pg_roles r
                WHERE r.rolname = 'andril_accounts_runtime'
                  AND has_schema_privilege(r.oid,'andril_identity','USAGE')
                  AND (
                    has_table_privilege(r.oid,'andril_identity.accounts','SELECT,INSERT,UPDATE')
                    OR has_table_privilege(r.oid,'andril_identity.account_language_preferences','SELECT,INSERT,UPDATE')
                    OR has_table_privilege(r.oid,'andril_identity.account_demographics','SELECT,INSERT,UPDATE')
                    OR has_table_privilege(r.oid,'andril_identity.account_policy_records','SELECT,INSERT,UPDATE')
                    OR has_table_privilege(r.oid,'andril_identity.account_starter_memberships','SELECT,INSERT,UPDATE')
                    OR has_table_privilege(r.oid,'andril_identity.private_module_profiles','SELECT,INSERT,UPDATE')
                  )
            ) THEN
                RAISE EXCEPTION 'Accounts runtime grants prevent security downgrade';
            END IF;
        END $guard$;
        DO $policies$
        DECLARE tbl text;
        BEGIN
            FOREACH tbl IN ARRAY ARRAY[
                'accounts','account_demographics','account_language_preferences',
                'account_policy_records','account_starter_memberships',
                'private_module_profiles'] LOOP
                EXECUTE format('DROP POLICY accounts_runtime_guard ON andril_identity.%I',tbl);
                EXECUTE format('DROP POLICY accounts_runtime_bound_read ON andril_identity.%I',tbl);
                EXECUTE format('DROP POLICY accounts_runtime_bound_insert ON andril_identity.%I',tbl);
                IF tbl = 'accounts' THEN
                    EXECUTE 'DROP POLICY accounts_runtime_bound_lock ON andril_identity.accounts';
                END IF;
                IF tbl <> 'accounts' THEN
                    EXECUTE format('DROP POLICY accounts_runtime_bound_update ON andril_identity.%I',tbl);
                END IF;
            END LOOP;
        END $policies$;
        DROP FUNCTION andril_identity.runtime_account_grant_matches(uuid,text);
        DROP FUNCTION andril_identity.runtime_grant_matches(uuid,text);
        DROP FUNCTION andril_identity.bind_runtime_operation_grant(uuid,uuid,text);
        DROP FUNCTION andril_identity.issue_runtime_operation_grant(uuid,text,integer,bigint);
        DROP TABLE andril_identity.runtime_operation_grants;
        """);
}
