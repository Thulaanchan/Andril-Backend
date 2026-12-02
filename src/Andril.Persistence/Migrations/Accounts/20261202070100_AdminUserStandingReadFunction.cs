using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Accounts;

/// <summary>
/// Minimized restricted-role SECURITY DEFINER reader for Admin user standing and module
/// lifecycle state (`B04-T06`). Enforces `users.standing.read` grant and exposes only
/// account state/lifecycle flags (never private profiles, emails, diaries, or messages).
/// </summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261202070100_AdminUserStandingReadFunction")]
public partial class AdminUserStandingReadFunction : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION andril_identity.admin_read_user_standing(
                p_operator_subject uuid,
                p_target_account_id uuid)
            RETURNS TABLE(
                account_id uuid,
                owner_state varchar,
                owner_revision bigint,
                owner_changed_at_utc timestamptz,
                module varchar,
                module_state varchar,
                module_revision bigint)
            LANGUAGE sql STABLE SECURITY DEFINER
            SET search_path = pg_catalog
            AS $fn$
                SELECT a.id,
                       COALESCE(s.state, 'Active')::varchar,
                       COALESCE(s.revision, 0)::bigint,
                       s.changed_at_utc,
                       l.module::varchar,
                       l.state::varchar,
                       l.revision::bigint
                  FROM andril_identity.accounts a
                  LEFT JOIN andril_identity.account_owner_states s ON s.account_id = a.id
                  LEFT JOIN andril_identity.account_module_lifecycles l ON l.account_id = a.id
                 WHERE a.id = p_target_account_id
                   AND andril_identity.admin_permission_current(p_operator_subject, 'users.standing.read', '')
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.admin_read_user_standing(uuid,uuid) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_identity.admin_read_user_standing(uuid,uuid);
            """);
    }
}
