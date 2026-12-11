using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.FinancialAuthority;

// Reconciles hosted history: this migration id was applied on production before the
// matching source entry existed. Up() is idempotent for already-provisioned databases.
[DbContext(typeof(FinancialAuthorityDbContext))]
[Migration("20261209081500_LockAccountSessionAuthorityRead")]
public sealed class LockAccountSessionAuthorityRead : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        FinancialAuthorityInitialModel.Configure(modelBuilder);

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE OR REPLACE FUNCTION andril_security_authority.provider_current_session(p_subject uuid, p_session uuid)
        RETURNS TABLE(subject_id uuid, session_id uuid, issuer text, valid boolean,
                      valid_until timestamp with time zone, checkpoint text)
        LANGUAGE sql STABLE SECURITY DEFINER
        SET search_path = pg_catalog, pg_temp AS $projection$
        WITH matched AS (
            SELECT s.not_after,
                   (s.not_after IS NULL OR s.not_after > clock_timestamp()) AS is_active
            FROM auth.sessions AS s
            WHERE s.id = p_session AND s.user_id = p_subject
            LIMIT 1
        )
        SELECT p_subject,
               p_session,
               'https://natnqhjuxvjizgkaqlhp.supabase.co/auth/v1'::text,
               coalesce((SELECT is_active FROM matched), false),
               (SELECT not_after FROM matched),
               CASE
                   WHEN coalesce((SELECT is_active FROM matched), false)
                       THEN 'supabase-auth-session-active'::text
                   ELSE 'supabase-auth-session-inactive'::text
               END;
        $projection$;

        REVOKE ALL ON FUNCTION andril_security_authority.provider_current_session(uuid, uuid) FROM PUBLIC;
        DO $grant_reader$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'andril_session_authority_reader') THEN
                GRANT EXECUTE ON FUNCTION andril_security_authority.provider_current_session(uuid, uuid)
                    TO andril_session_authority_reader;
            END IF;
        END $grant_reader$;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $retained$ BEGIN
            IF EXISTS (SELECT 1 FROM andril_security_authority.change_audit) THEN
                RAISE EXCEPTION 'Retained authority data prevents downgrade';
            END IF;
        END $retained$;
        DROP FUNCTION IF EXISTS andril_security_authority.provider_current_session(uuid, uuid);
        """);
}