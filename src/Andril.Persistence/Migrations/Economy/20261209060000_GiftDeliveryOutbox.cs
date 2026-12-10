using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Economy;

[DbContext(typeof(EconomyDbContext))]
[Migration("20261209060000_GiftDeliveryOutbox")]
public sealed class GiftDeliveryOutbox : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE andril_economy.gift_delivery_outbox (
            settlement_id uuid PRIMARY KEY
                REFERENCES andril_economy.coin_settlements(id) ON DELETE RESTRICT,
            sender_account_id uuid NOT NULL CHECK (sender_account_id <> '00000000-0000-0000-0000-000000000000'::uuid),
            recipient_account_id uuid NOT NULL CHECK (recipient_account_id <> '00000000-0000-0000-0000-000000000000'::uuid),
            recipient_profile_id uuid NOT NULL CHECK (recipient_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
            module character varying(16) COLLATE "C" NOT NULL CHECK (module IN ('learning','hobbies','social')),
            gift_id character varying(64) COLLATE "C" NOT NULL CHECK (btrim(gift_id) <> ''),
            state character varying(24) COLLATE "C" NOT NULL DEFAULT 'pending'
                CHECK (state IN ('pending','delivering','delivered','retryable_failure','reconciliation_required')),
            attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
            next_attempt_at_utc timestamptz NULL CHECK (next_attempt_at_utc IS NULL OR isfinite(next_attempt_at_utc)),
            delivered_at_utc timestamptz NULL CHECK (delivered_at_utc IS NULL OR isfinite(delivered_at_utc)),
            last_error_code character varying(64) COLLATE "C" NULL
                CHECK (last_error_code IS NULL OR last_error_code ~ '^[a-z0-9_]{1,64}$'),
            created_at_utc timestamptz NOT NULL CHECK (isfinite(created_at_utc)),
            updated_at_utc timestamptz NOT NULL CHECK (isfinite(updated_at_utc)),
            version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
            CONSTRAINT ck_gift_delivery_distinct_accounts CHECK (sender_account_id <> recipient_account_id),
            CONSTRAINT ck_gift_delivery_timestamp CHECK ((state = 'delivered') = (delivered_at_utc IS NOT NULL))
        );
        -- Historical gift settlements do not carry provider delivery evidence.
        -- Keep them visible for reconciliation; never infer they were delivered.
        INSERT INTO andril_economy.gift_delivery_outbox(
            settlement_id,sender_account_id,recipient_account_id,recipient_profile_id,module,gift_id,
            state,attempt_count,last_error_code,created_at_utc,updated_at_utc)
        SELECT s.id,s.sender_account,s.recipient_account,s.recipient_profile,s.module,s.product,
               'reconciliation_required',0,'legacy_delivery_unknown',s.created_at,s.created_at
        FROM andril_economy.coin_settlements s WHERE s.kind = 'Gift';
        INSERT INTO andril_economy.financial_reconciliation(id,account_id,reference,reason,created_at)
        SELECT gen_random_uuid(),s.sender_account,s.id,'gift_delivery_legacy_unknown',s.created_at
        FROM andril_economy.coin_settlements s WHERE s.kind = 'Gift'
        ON CONFLICT (account_id,reference,reason) DO NOTHING;
        CREATE INDEX ix_gift_delivery_pending ON andril_economy.gift_delivery_outbox(next_attempt_at_utc, created_at_utc)
            WHERE state IN ('pending','retryable_failure');
        REVOKE ALL ON TABLE andril_economy.gift_delivery_outbox FROM PUBLIC;
        DO $roles$ DECLARE role_name text;
        BEGIN
            FOREACH role_name IN ARRAY ARRAY['anon','authenticated'] LOOP
                IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = role_name) THEN
                    EXECUTE format('REVOKE ALL ON TABLE andril_economy.gift_delivery_outbox FROM %I', role_name);
                END IF;
            END LOOP;
        END $roles$;
        ALTER TABLE andril_economy.gift_delivery_outbox ENABLE ROW LEVEL SECURITY;
        CREATE POLICY gift_delivery_finance_accounts_scope ON andril_economy.gift_delivery_outbox
            FOR SELECT USING (
                sender_account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[])
                OR recipient_account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[]));
        CREATE POLICY gift_delivery_finance_accounts_insert ON andril_economy.gift_delivery_outbox
            FOR INSERT WITH CHECK (
                sender_account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[])
                AND recipient_account_id = ANY (COALESCE(NULLIF(current_setting('andril.finance_accounts', true), ''), '{}')::uuid[]));

        CREATE FUNCTION andril_economy.record_gift_delivery_reconciliation()
        RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        BEGIN
            IF NEW.state IN ('retryable_failure','reconciliation_required')
               AND (TG_OP = 'INSERT' OR OLD.state IS DISTINCT FROM NEW.state) THEN
                INSERT INTO andril_economy.financial_reconciliation(id,account_id,reference,reason,created_at)
                VALUES (gen_random_uuid(),NEW.sender_account_id,NEW.settlement_id,
                    'gift_delivery_' || NEW.state,NEW.updated_at_utc)
                ON CONFLICT (account_id,reference,reason) DO NOTHING;
            END IF;
            RETURN NEW;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_economy.record_gift_delivery_reconciliation() FROM PUBLIC;
        CREATE TRIGGER gift_delivery_reconciliation_after_change
            AFTER INSERT OR UPDATE OF state ON andril_economy.gift_delivery_outbox
            FOR EACH ROW EXECUTE FUNCTION andril_economy.record_gift_delivery_reconciliation();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER IF EXISTS gift_delivery_reconciliation_after_change ON andril_economy.gift_delivery_outbox;
        DROP FUNCTION IF EXISTS andril_economy.record_gift_delivery_reconciliation();
        DROP TABLE IF EXISTS andril_economy.gift_delivery_outbox;
        """);
}
