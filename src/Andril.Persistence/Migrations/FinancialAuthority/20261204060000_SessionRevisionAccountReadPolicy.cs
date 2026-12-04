using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.FinancialAuthority;

// A restricted session reader may resolve only the account owned by its
// verified subject. Runtime grants remain separate from this RLS policy.
[DbContext(typeof(FinancialAuthorityDbContext))]
[Migration("20261204060000_SessionRevisionAccountReadPolicy")]
public sealed class SessionRevisionAccountReadPolicy : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) => FinancialAuthorityInitialModel.Configure(modelBuilder);

    protected override void Up(MigrationBuilder b) => b.Sql("""
        CREATE POLICY financial_authority_session_account_read ON andril_identity.accounts FOR SELECT USING (
          current_setting('andril.authority_read',true)='session'
          AND supabase_user_id=nullif(current_setting('andril.subject',true),'')::uuid);
        """);

    protected override void Down(MigrationBuilder b) => b.Sql("""
        DROP POLICY financial_authority_session_account_read ON andril_identity.accounts;
        """);
}
