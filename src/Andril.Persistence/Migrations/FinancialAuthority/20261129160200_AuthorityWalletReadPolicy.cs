using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.FinancialAuthority;

// Requires the existing Accounts and Economy chains first and the same authorized
// M2 migration owner. Creates only a SELECT policy, no runtime grant or write rule.
[DbContext(typeof(FinancialAuthorityDbContext))]
[Migration("20261129160200_AuthorityWalletReadPolicy")]
public sealed class AuthorityWalletReadPolicy : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) => FinancialAuthorityDbContext.ConfigureModel(modelBuilder);

    protected override void Up(MigrationBuilder b) => b.Sql("""
        CREATE POLICY financial_authority_account_read ON andril_identity.accounts FOR SELECT USING (
          current_setting('andril.authority_read',true)='wallet'
          AND supabase_user_id=nullif(current_setting('andril.subject',true),'')::uuid);
        CREATE POLICY financial_authority_wallet_read ON andril_economy.coin_wallets FOR SELECT USING (
          account_id=nullif(current_setting('andril.account',true),'')::uuid
          AND EXISTS(SELECT 1 FROM andril_identity.accounts a WHERE a.id=account_id
            AND a.supabase_user_id=nullif(current_setting('andril.subject',true),'')::uuid)
          AND EXISTS(SELECT 1 FROM andril_identity.account_owner_states l WHERE l.account_id=coin_wallets.account_id AND l.state='Active')
          AND EXISTS(SELECT 1 FROM andril_security_authority.wallet_read_eligibility e
            WHERE e.account_id=coin_wallets.account_id AND e.wallet_read_allowed)
          AND EXISTS(SELECT 1 FROM andril_security_authority.sessions s WHERE s.account_id=coin_wallets.account_id
            AND s.session_id=nullif(current_setting('andril.authority_session',true),'')::uuid
            AND s.revoked_at IS NULL AND s.invalidated_at IS NULL AND s.expires_at>clock_timestamp()));
        """);

    protected override void Down(MigrationBuilder b) => b.Sql("""
        DO $retained$ BEGIN
          IF EXISTS(SELECT 1 FROM andril_security_authority.change_audit) THEN
            RAISE EXCEPTION 'Retained authority data prevents downgrade'; END IF;
        END $retained$;
        DROP POLICY financial_authority_wallet_read ON andril_economy.coin_wallets;
        DROP POLICY financial_authority_account_read ON andril_identity.accounts;
        """);
}
