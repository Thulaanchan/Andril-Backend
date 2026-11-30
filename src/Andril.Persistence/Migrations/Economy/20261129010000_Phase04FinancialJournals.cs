using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Economy;

// Explicit SQL journals are intentionally unmapped: callers use parameterized commands
// through EconomyDbContext's existing transaction. The current EF target model also
// records the forward wallet ownership Restrict constraint.
public sealed partial class Phase04FinancialJournals : Migration
{
    protected override void Up(MigrationBuilder b)
    {
        b.Sql("""
            CREATE TABLE andril_economy.coin_settlements (
                id uuid PRIMARY KEY, sender_account uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                recipient_account uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                sender_profile uuid NOT NULL, recipient_profile uuid NOT NULL,
                module text NOT NULL CHECK(module IN ('learning','hobbies','social')),
                kind text NOT NULL CHECK(kind IN ('Transfer','Gift')), product text NOT NULL,
                coins bigint NOT NULL CHECK(coins > 0), request_key uuid NOT NULL, intent text NOT NULL,
                created_at timestamptz NOT NULL, notification_pending boolean NOT NULL DEFAULT true,
                CHECK(sender_account <> recipient_account), UNIQUE(sender_account,kind,request_key));
            CREATE TABLE andril_economy.purchase_orders (
                id uuid PRIMARY KEY, account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                request_key uuid NOT NULL, product text NOT NULL, catalogue_version text NOT NULL,
                provider text NOT NULL, currency text NOT NULL, minor_units integer NOT NULL CHECK(minor_units > 0),
                coins bigint NOT NULL CHECK(coins >= 0), premium_plan text NULL,
                verification text NOT NULL CHECK(verification IN ('Pending','Successful','Failed','Cancelled','Refunded','Chargeback')),
                fulfillment text NOT NULL CHECK(fulfillment IN ('Pending','Complete','ReconciliationRequired','Reversed')),
                provider_transaction text NULL, effective_at timestamptz NULL, expires_at timestamptz NULL, upgrade_quote uuid NULL, created_at timestamptz NOT NULL,
                UNIQUE(account_id,request_key), UNIQUE(provider,provider_transaction),
                CHECK((coins > 0 AND premium_plan IS NULL) OR (coins = 0 AND premium_plan IS NOT NULL)));
            CREATE TABLE andril_economy.payment_events (
                provider text NOT NULL, event_id text NOT NULL, purchase_id uuid NOT NULL REFERENCES andril_economy.purchase_orders(id) ON DELETE RESTRICT,
                intent text NOT NULL, outcome text NOT NULL, provider_transaction text NOT NULL, created_at timestamptz NOT NULL, PRIMARY KEY(provider,event_id));
            CREATE TABLE andril_economy.premium_coverages (
                purchase_id uuid PRIMARY KEY REFERENCES andril_economy.purchase_orders(id) ON DELETE RESTRICT,
                account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                coverage text NOT NULL CHECK(coverage IN ('learning','hobbies','social','full')),
                effective_at timestamptz NOT NULL, expires_at timestamptz NOT NULL,
                renewal_cancelled boolean NOT NULL DEFAULT false, revoked boolean NOT NULL DEFAULT false,
                CHECK(expires_at > effective_at));
            CREATE TABLE andril_economy.financial_reconciliation (
                id uuid PRIMARY KEY, account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                reference uuid NOT NULL, reason text NOT NULL, created_at timestamptz NOT NULL,
                UNIQUE(account_id,reference,reason));
            CREATE TABLE andril_economy.premium_upgrade_quotes (
                id uuid PRIMARY KEY, account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                full_plan text NOT NULL, credit_minor_units integer NOT NULL CHECK(credit_minor_units >= 0),
                calculated_at timestamptz NOT NULL, expires_at timestamptz NOT NULL,
                billing_version text NOT NULL, source_intent text NOT NULL, replaced_purchases uuid[] NOT NULL, consumed_by uuid NULL UNIQUE,
                CHECK(expires_at > calculated_at));
            ALTER TABLE andril_economy.purchase_orders ADD FOREIGN KEY(upgrade_quote) REFERENCES andril_economy.premium_upgrade_quotes(id) ON DELETE RESTRICT;
            CREATE FUNCTION andril_economy.reject_financial_history_mutation() RETURNS trigger
            LANGUAGE plpgsql SET search_path=pg_catalog AS $$ BEGIN
                RAISE EXCEPTION 'financial history is append only'; END $$;
            CREATE TRIGGER settlement_history_immutable BEFORE UPDATE OR DELETE ON andril_economy.coin_settlements
                FOR EACH ROW EXECUTE FUNCTION andril_economy.reject_financial_history_mutation();
            CREATE TRIGGER coin_history_immutable BEFORE UPDATE OR DELETE ON andril_economy.coin_transactions
                FOR EACH ROW EXECUTE FUNCTION andril_economy.reject_financial_history_mutation();
            CREATE TRIGGER gift_history_immutable BEFORE UPDATE OR DELETE ON andril_economy.gift_transactions
                FOR EACH ROW EXECUTE FUNCTION andril_economy.reject_financial_history_mutation();
            CREATE TRIGGER payment_events_immutable BEFORE UPDATE OR DELETE ON andril_economy.payment_events
                FOR EACH ROW EXECUTE FUNCTION andril_economy.reject_financial_history_mutation();
            CREATE TRIGGER reconciliation_immutable BEFORE UPDATE OR DELETE ON andril_economy.financial_reconciliation
                FOR EACH ROW EXECUTE FUNCTION andril_economy.reject_financial_history_mutation();
            ALTER TABLE andril_economy.coin_wallets DROP CONSTRAINT fk_coin_wallets_accounts;
            ALTER TABLE andril_economy.coin_wallets ADD CONSTRAINT fk_coin_wallets_accounts
                FOREIGN KEY(account_id) REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT;
            """);
        foreach (var table in new[] { "coin_settlements", "purchase_orders", "premium_coverages", "financial_reconciliation", "premium_upgrade_quotes" })
        {
            var predicate = table == "coin_settlements"
                ? "sender_account = ANY(COALESCE(NULLIF(current_setting('andril.finance_accounts',true),''),'{}')::uuid[]) OR recipient_account = ANY(COALESCE(NULLIF(current_setting('andril.finance_accounts',true),''),'{}')::uuid[])"
                : "account_id = ANY(COALESCE(NULLIF(current_setting('andril.finance_accounts',true),''),'{}')::uuid[])";
            b.Sql($"ALTER TABLE andril_economy.{table} ENABLE ROW LEVEL SECURITY; ALTER TABLE andril_economy.{table} FORCE ROW LEVEL SECURITY; CREATE POLICY phase04_scope ON andril_economy.{table} USING ({predicate}) WITH CHECK ({predicate});");
        }
        b.Sql("""
            ALTER TABLE andril_economy.payment_events ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_economy.payment_events FORCE ROW LEVEL SECURITY;
            CREATE POLICY phase04_scope ON andril_economy.payment_events USING
                (EXISTS(SELECT 1 FROM andril_economy.purchase_orders p WHERE p.id=purchase_id))
                WITH CHECK(EXISTS(SELECT 1 FROM andril_economy.purchase_orders p WHERE p.id=purchase_id));
            """);
    }
    protected override void Down(MigrationBuilder b)
    {
        b.Sql("""
            ALTER TABLE andril_economy.coin_settlements NO FORCE ROW LEVEL SECURITY;
            ALTER TABLE andril_economy.purchase_orders NO FORCE ROW LEVEL SECURITY;
            ALTER TABLE andril_economy.financial_reconciliation NO FORCE ROW LEVEL SECURITY;
            ALTER TABLE andril_economy.premium_upgrade_quotes NO FORCE ROW LEVEL SECURITY;
            DO $$ BEGIN IF EXISTS(SELECT 1 FROM andril_economy.coin_settlements)
                OR EXISTS(SELECT 1 FROM andril_economy.purchase_orders)
                OR EXISTS(SELECT 1 FROM andril_economy.financial_reconciliation)
                OR EXISTS(SELECT 1 FROM andril_economy.premium_upgrade_quotes)
                OR EXISTS(SELECT 1 FROM andril_economy.coin_transactions)
                OR EXISTS(SELECT 1 FROM andril_economy.gift_transactions)
                OR EXISTS(SELECT 1 FROM andril_economy.coin_wallets WHERE balance <> 0)
                THEN RAISE EXCEPTION 'retained financial journals prevent downgrade'; END IF; END $$;
            DROP TRIGGER coin_history_immutable ON andril_economy.coin_transactions;
            DROP TRIGGER gift_history_immutable ON andril_economy.gift_transactions;
            ALTER TABLE andril_economy.purchase_orders DROP COLUMN upgrade_quote;
            DROP TABLE andril_economy.premium_upgrade_quotes, andril_economy.financial_reconciliation,
                andril_economy.premium_coverages, andril_economy.payment_events, andril_economy.purchase_orders,
                andril_economy.coin_settlements;
            DROP FUNCTION andril_economy.reject_financial_history_mutation();
            ALTER TABLE andril_economy.coin_wallets DROP CONSTRAINT fk_coin_wallets_accounts;
            ALTER TABLE andril_economy.coin_wallets ADD CONSTRAINT fk_coin_wallets_accounts
                FOREIGN KEY(account_id) REFERENCES andril_identity.accounts(id) ON DELETE CASCADE;
            """);
    }
}
