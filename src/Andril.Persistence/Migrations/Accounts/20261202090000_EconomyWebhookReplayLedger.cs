using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Accounts;

/// <summary>
/// Persisted cryptographic webhook replay prevention ledger (`B04-T18`) enforced under
/// `FORCE ROW LEVEL SECURITY` with minimized `SECURITY DEFINER` reservation function.
/// Replaces process-local in-memory replay tracking across restarts and instances.
/// </summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261202090000_EconomyWebhookReplayLedger")]
public partial class EconomyWebhookReplayLedger : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE andril_identity.economy_webhook_replays (
                provider varchar(32) COLLATE "C" NOT NULL
                    CHECK (length(btrim(provider)) > 0),
                event_id varchar(160) COLLATE "C" NOT NULL
                    CHECK (length(btrim(event_id)) > 0),
                intent_hash varchar(64) COLLATE "C" NOT NULL
                    CHECK (intent_hash COLLATE "C" ~ '^[0-9A-Fa-f]{64}$'),
                observed_at_utc timestamptz NOT NULL CHECK (isfinite(observed_at_utc)),
                PRIMARY KEY (provider, event_id)
            );

            REVOKE ALL ON andril_identity.economy_webhook_replays FROM PUBLIC;
            ALTER TABLE andril_identity.economy_webhook_replays ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_identity.economy_webhook_replays FORCE ROW LEVEL SECURITY;
            CREATE POLICY webhook_replay_authority_owner ON andril_identity.economy_webhook_replays
                TO CURRENT_USER USING (true) WITH CHECK (true);

            CREATE FUNCTION andril_identity.reserve_webhook_replay(
                p_provider varchar,
                p_event_id varchar,
                p_intent_hash varchar,
                p_now timestamptz)
            RETURNS text
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            DECLARE
                v_provider varchar(32);
                v_event_id varchar(160);
                v_hash varchar(64);
                v_existing varchar(64);
            BEGIN
                IF p_provider IS NULL OR p_event_id IS NULL OR p_intent_hash IS NULL
                   OR p_now IS NULL OR NOT isfinite(p_now) THEN
                    RETURN 'InvalidHeader';
                END IF;

                v_provider := lower(btrim(p_provider));
                v_event_id := btrim(p_event_id);
                v_hash := lower(btrim(p_intent_hash));
                IF length(v_provider) = 0 OR length(v_event_id) = 0 OR v_hash COLLATE "C" !~ '^[0-9a-f]{64}$' THEN
                    RETURN 'InvalidHeader';
                END IF;

                INSERT INTO andril_identity.economy_webhook_replays(
                    provider, event_id, intent_hash, observed_at_utc)
                VALUES (v_provider, v_event_id, v_hash, p_now)
                ON CONFLICT (provider, event_id) DO NOTHING;

                IF FOUND THEN
                    RETURN 'Verified';
                END IF;

                SELECT r.intent_hash INTO v_existing
                  FROM andril_identity.economy_webhook_replays r
                 WHERE r.provider = v_provider AND r.event_id = v_event_id
                 LIMIT 1;

                IF v_existing = v_hash THEN
                    RETURN 'DuplicateReplay';
                END IF;

                RETURN 'PayloadMismatch';
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.reserve_webhook_replay(varchar,varchar,varchar,timestamptz) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_identity.reserve_webhook_replay(varchar,varchar,varchar,timestamptz);
            DROP TABLE IF EXISTS andril_identity.economy_webhook_replays;
            """);
    }
}
