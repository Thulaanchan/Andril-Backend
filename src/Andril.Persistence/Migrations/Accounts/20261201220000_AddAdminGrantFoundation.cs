using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Accounts;

/// <summary>
/// Explicit operator-applied M2 canonical grant foundation; unmanaged SQL-only entities.
/// No EF model, exposed endpoint, staff grant, public DB permission or startup migration.
/// Access to the SECURITY DEFINER read function requires a separately reviewed explicit
/// database role GRANT; default is DENY for all runtime roles.
/// </summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261201220000_AddAdminGrantFoundation")]
public sealed class AddAdminGrantFoundation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE andril_identity.admin_permission_grants (
                subject_id uuid NOT NULL REFERENCES andril_identity.accounts(supabase_user_id) ON DELETE RESTRICT,
                permission varchar(120) COLLATE "C" NOT NULL,
                module_scope varchar(16) COLLATE "C" NOT NULL DEFAULT '',
                active boolean NOT NULL,
                revision bigint NOT NULL CHECK (revision > 0),
                granted_at_utc timestamptz NOT NULL,
                expires_at_utc timestamptz NOT NULL,
                revoked_at_utc timestamptz NULL,
                PRIMARY KEY (subject_id, permission, module_scope),
                CONSTRAINT ck_admin_grant_permission CHECK
                  (permission COLLATE "C" ~ '^[a-zA-Z][a-zA-Z0-9]*([._-][a-zA-Z0-9]+)+$'),
                CONSTRAINT ck_admin_grant_scope CHECK
                  (module_scope IN ('', 'learning', 'hobbies', 'social')),
                CONSTRAINT ck_admin_grant_times CHECK
                  (isfinite(granted_at_utc) AND isfinite(expires_at_utc) AND
                   expires_at_utc > granted_at_utc AND
                   (revoked_at_utc IS NULL OR (isfinite(revoked_at_utc) AND revoked_at_utc >= granted_at_utc))),
                CONSTRAINT ck_admin_grant_revocation CHECK
                  ((active AND revoked_at_utc IS NULL) OR (NOT active AND revoked_at_utc IS NOT NULL))
            );

            CREATE TABLE andril_identity.admin_permission_grant_audit (
                request_key uuid PRIMARY KEY,
                subject_id uuid NOT NULL,
                operator_subject_id uuid NOT NULL REFERENCES andril_identity.accounts(supabase_user_id) ON DELETE RESTRICT,
                permission varchar(120) COLLATE "C" NOT NULL,
                module_scope varchar(16) COLLATE "C" NOT NULL,
                operation varchar(8) COLLATE "C" NOT NULL,
                intent_hash varchar(64) COLLATE "C" NOT NULL,
                resulting_revision bigint NOT NULL CHECK (resulting_revision > 0),
                recorded_at_utc timestamptz NOT NULL CHECK (isfinite(recorded_at_utc)),
                CONSTRAINT ck_admin_audit_request CHECK (request_key <> '00000000-0000-0000-0000-000000000000'::uuid),
                CONSTRAINT ck_admin_audit_operation CHECK (operation IN ('Grant', 'Revoke')),
                CONSTRAINT ck_admin_audit_intent CHECK (intent_hash COLLATE "C" ~ '^[0-9A-F]{64}
                CONSTRAINT fk_admin_audit_grant FOREIGN KEY (subject_id, permission, module_scope)
                    REFERENCES andril_identity.admin_permission_grants(subject_id, permission, module_scope)
                    ON DELETE RESTRICT
            );

            CREATE INDEX ix_admin_grants_active_expiry
                ON andril_identity.admin_permission_grants(expires_at_utc)
                WHERE active;

            REVOKE ALL ON andril_identity.admin_permission_grants FROM PUBLIC;
            REVOKE ALL ON andril_identity.admin_permission_grant_audit FROM PUBLIC;
            ALTER TABLE andril_identity.admin_permission_grants ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_identity.admin_permission_grant_audit ENABLE ROW LEVEL SECURITY;
            -- No end-user RLS policies. Only a reviewed DB-owner SECURITY DEFINER
            -- function may read grants. No runtime mutation grants are provisioned.

            CREATE FUNCTION andril_identity.admin_permission_current(
                p_subject uuid, p_permission text, p_scope text)
            RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER
            SET search_path = pg_catalog
            AS $fn$
                SELECT p_subject IS NOT NULL AND p_subject <> '00000000-0000-0000-0000-000000000000'::uuid
                  AND p_permission IS NOT NULL AND p_scope IS NOT NULL
                  AND EXISTS (
                    SELECT 1
                      FROM andril_identity.admin_permission_grants g
                      JOIN andril_identity.accounts a ON a.supabase_user_id = g.subject_id
                      JOIN andril_identity.account_owner_states st ON st.account_id = a.id
                     WHERE g.subject_id = p_subject
                       AND g.permission = p_permission COLLATE "C"
                       AND g.module_scope = p_scope COLLATE "C"
                       AND g.active AND g.revoked_at_utc IS NULL
                       AND g.expires_at_utc > transaction_timestamp()
                       AND st.state = 'Active'
                   )
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.admin_permission_current(uuid,text,text) FROM PUBLIC;

            CREATE FUNCTION andril_identity.admin_audit_immutable() RETURNS trigger
            LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog AS $fn$
            BEGIN
                RAISE EXCEPTION 'Admin grant audit is immutable' USING ERRCODE='55000';
            END $fn$;
            REVOKE ALL ON FUNCTION andril_identity.admin_audit_immutable() FROM PUBLIC;
            CREATE TRIGGER admin_grant_audit_immutable BEFORE UPDATE OR DELETE
              ON andril_identity.admin_permission_grant_audit
              FOR EACH ROW EXECUTE FUNCTION andril_identity.admin_audit_immutable();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $guard$
            BEGIN
              IF EXISTS(SELECT 1 FROM andril_identity.admin_permission_grants)
                OR EXISTS(SELECT 1 FROM andril_identity.admin_permission_grant_audit) THEN
                 RAISE EXCEPTION 'Retained Admin grants/audit prevent downgrade';
              END IF;
            END $guard$;
            DROP FUNCTION andril_identity.admin_permission_current(uuid,text,text);
            DROP TRIGGER admin_grant_audit_immutable ON andril_identity.admin_permission_grant_audit;
            DROP FUNCTION andril_identity.admin_audit_immutable();
            DROP TABLE andril_identity.admin_permission_grant_audit;
            DROP TABLE andril_identity.admin_permission_grants;
            """);
    }
}
),
                CONSTRAINT fk_admin_audit_grant FOREIGN KEY (subject_id, permission, module_scope)
                    REFERENCES andril_identity.admin_permission_grants(subject_id, permission, module_scope)
                    ON DELETE RESTRICT
            );

            CREATE INDEX ix_admin_grants_active_expiry
                ON andril_identity.admin_permission_grants(expires_at_utc)
                WHERE active;

            REVOKE ALL ON andril_identity.admin_permission_grants FROM PUBLIC;
            REVOKE ALL ON andril_identity.admin_permission_grant_audit FROM PUBLIC;
            ALTER TABLE andril_identity.admin_permission_grants ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_identity.admin_permission_grant_audit ENABLE ROW LEVEL SECURITY;
            -- No end-user RLS policies. Only a reviewed DB-owner SECURITY DEFINER
            -- function may read grants. No runtime mutation grants are provisioned.

            CREATE FUNCTION andril_identity.admin_permission_current(
                p_subject uuid, p_permission text, p_scope text)
            RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER
            SET search_path = pg_catalog
            AS $fn$
                SELECT p_subject IS NOT NULL AND p_subject <> '00000000-0000-0000-0000-000000000000'::uuid
                  AND p_permission IS NOT NULL AND p_scope IS NOT NULL
                  AND EXISTS (
                    SELECT 1
                      FROM andril_identity.admin_permission_grants g
                      JOIN andril_identity.accounts a ON a.supabase_user_id = g.subject_id
                      JOIN andril_identity.account_owner_states st ON st.account_id = a.id
                     WHERE g.subject_id = p_subject
                       AND g.permission = p_permission COLLATE "C"
                       AND g.module_scope = p_scope COLLATE "C"
                       AND g.active AND g.revoked_at_utc IS NULL
                       AND g.expires_at_utc > transaction_timestamp()
                       AND st.state = 'Active'
                   )
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.admin_permission_current(uuid,text,text) FROM PUBLIC;

            CREATE FUNCTION andril_identity.admin_audit_immutable() RETURNS trigger
            LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog AS $fn$
            BEGIN
                RAISE EXCEPTION 'Admin grant audit is immutable' USING ERRCODE='55000';
            END $fn$;
            REVOKE ALL ON FUNCTION andril_identity.admin_audit_immutable() FROM PUBLIC;
            CREATE TRIGGER admin_grant_audit_immutable BEFORE UPDATE OR DELETE
              ON andril_identity.admin_permission_grant_audit
              FOR EACH ROW EXECUTE FUNCTION andril_identity.admin_audit_immutable();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $guard$
            BEGIN
              IF EXISTS(SELECT 1 FROM andril_identity.admin_permission_grants)
                OR EXISTS(SELECT 1 FROM andril_identity.admin_permission_grant_audit) THEN
                 RAISE EXCEPTION 'Retained Admin grants/audit prevent downgrade';
              END IF;
            END $guard$;
            DROP FUNCTION andril_identity.admin_permission_current(uuid,text,text);
            DROP TRIGGER admin_grant_audit_immutable ON andril_identity.admin_permission_grant_audit;
            DROP FUNCTION andril_identity.admin_audit_immutable();
            DROP TABLE andril_identity.admin_permission_grant_audit;
            DROP TABLE andril_identity.admin_permission_grants;
            """);
    }
}
