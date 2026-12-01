using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Economy;

/// <summary>
/// Hardens schema/table PUBLIC, anon, and authenticated revocations and adds finance-account
/// scoped Row Level Security policies across base Economy tables while explicitly preserving
/// <c>NO FORCE ROW LEVEL SECURITY</c> on <c>andril_economy.premium_entitlements</c>.
/// </summary>
public partial class HardenEconomyAndPremiumSecurity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            REVOKE ALL ON SCHEMA andril_economy FROM PUBLIC;

            DO $$
            DECLARE
                tbl text;
                role_name text;
                managed_tables text[] := ARRAY[
                    'coin_wallets', 'coin_transactions', 'gift_transactions',
                    'coin_settlements', 'purchase_orders', 'payment_events',
                    'premium_coverages', 'financial_reconciliation', 'premium_upgrade_quotes'];
            BEGIN
                FOREACH tbl IN ARRAY managed_tables LOOP
                    EXECUTE format('REVOKE ALL ON TABLE andril_economy.%I FROM PUBLIC', tbl);
                    FOREACH role_name IN ARRAY ARRAY['anon', 'authenticated'] LOOP
                        IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = role_name) THEN
                            EXECUTE format('REVOKE ALL ON TABLE andril_economy.%I FROM %I', tbl, role_name);
                        END IF;
                    END LOOP;
                END LOOP;

                FOREACH role_name IN ARRAY ARRAY['anon', 'authenticated'] LOOP
                    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = role_name) THEN
                        EXECUTE format('REVOKE ALL ON SCHEMA andril_economy FROM %I', role_name);
                    END IF;
                END LOOP;
            END $$;

            CREATE POLICY coin_wallets_finance_accounts_scope ON andril_economy.coin_wallets
                USING (
                    account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[])
                )
                WITH CHECK (
                    account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[])
                );

            CREATE POLICY coin_transactions_finance_accounts_scope ON andril_economy.coin_transactions
                FOR SELECT
                USING (
                    account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[])
                );

            CREATE POLICY coin_transactions_finance_accounts_insert ON andril_economy.coin_transactions
                FOR INSERT
                WITH CHECK (
                    account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[])
                );

            CREATE POLICY gift_transactions_finance_accounts_scope ON andril_economy.gift_transactions
                FOR SELECT
                USING (
                    sender_account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[])
                    OR recipient_account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[])
                );

            CREATE POLICY gift_transactions_finance_accounts_insert ON andril_economy.gift_transactions
                FOR INSERT
                WITH CHECK (
                    sender_account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[])
                    AND recipient_account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[])
                );
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP POLICY IF EXISTS gift_transactions_finance_accounts_insert ON andril_economy.gift_transactions;
            DROP POLICY IF EXISTS gift_transactions_finance_accounts_scope ON andril_economy.gift_transactions;
            DROP POLICY IF EXISTS coin_transactions_finance_accounts_insert ON andril_economy.coin_transactions;
            DROP POLICY IF EXISTS coin_transactions_finance_accounts_scope ON andril_economy.coin_transactions;
            DROP POLICY IF EXISTS coin_wallets_finance_accounts_scope ON andril_economy.coin_wallets;
            """);
    }
}
