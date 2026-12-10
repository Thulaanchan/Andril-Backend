using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Messaging;

[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261209080000_MessagingLiveStreamCleanup")]
public sealed class MessagingLiveStreamCleanup : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE andril_chat.live_stream_sessions
            ADD COLUMN provider_cleanup_complete boolean NOT NULL DEFAULT false,
            ADD COLUMN provider_cleanup_attempt_count integer NOT NULL DEFAULT 0
                CHECK (provider_cleanup_attempt_count >= 0),
            ADD COLUMN provider_cleanup_claim_until_utc timestamptz NULL
                CHECK (provider_cleanup_claim_until_utc IS NULL OR isfinite(provider_cleanup_claim_until_utc)),
            ADD COLUMN provider_cleanup_next_attempt_utc timestamptz NULL
                CHECK (provider_cleanup_next_attempt_utc IS NULL OR isfinite(provider_cleanup_next_attempt_utc));

        CREATE FUNCTION andril_chat.claim_due_live_stream_cleanup(in_limit integer, in_now timestamptz)
        RETURNS TABLE(stream_id uuid, room_name varchar, state varchar)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE bounded integer;
        DECLARE claimed record;
        BEGIN
            IF in_now IS NULL OR NOT isfinite(in_now) OR in_limit IS NULL OR in_limit < 1 THEN
                RETURN;
            END IF;
            bounded := least(in_limit, 100);
            FOR claimed IN
                WITH due AS (
                    SELECT s.stream_id
                    FROM andril_chat.live_stream_sessions s
                    WHERE NOT s.provider_cleanup_complete
                      AND (s.provider_cleanup_next_attempt_utc IS NULL OR s.provider_cleanup_next_attempt_utc <= in_now)
                      AND (s.provider_cleanup_claim_until_utc IS NULL OR s.provider_cleanup_claim_until_utc <= in_now)
                      AND (s.state IN ('ended','revoked','expired','failed')
                           OR (s.state IN ('pending','live') AND s.expires_at_utc <= in_now))
                    ORDER BY s.expires_at_utc, s.stream_id
                    FOR UPDATE SKIP LOCKED
                    LIMIT bounded
                )
                UPDATE andril_chat.live_stream_sessions s
                SET state = CASE WHEN s.state IN ('pending','live') THEN 'expired' ELSE s.state END,
                    ended_at_utc = CASE WHEN s.state IN ('pending','live') THEN in_now ELSE s.ended_at_utc END,
                    version = s.version + CASE WHEN s.state IN ('pending','live') THEN 1 ELSE 0 END,
                    provider_cleanup_attempt_count = s.provider_cleanup_attempt_count + 1,
                    provider_cleanup_claim_until_utc = in_now + interval '2 minutes'
                FROM due
                WHERE s.stream_id = due.stream_id
                RETURNING s.stream_id, s.room_name, s.state
            LOOP
                UPDATE andril_chat.live_stream_participants p
                SET revoked_at_utc = COALESCE(p.revoked_at_utc, in_now), version = p.version + 1
                WHERE p.stream_id = claimed.stream_id AND p.revoked_at_utc IS NULL;
                stream_id := claimed.stream_id;
                room_name := claimed.room_name;
                state := claimed.state;
                RETURN NEXT;
            END LOOP;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.claim_due_live_stream_cleanup(integer,timestamptz) FROM PUBLIC;

        CREATE FUNCTION andril_chat.complete_live_stream_cleanup(
            in_stream_id uuid, in_succeeded boolean, in_now timestamptz)
        RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE attempts integer;
        BEGIN
            IF in_stream_id IS NULL OR in_succeeded IS NULL OR in_now IS NULL OR NOT isfinite(in_now) THEN
                RETURN false;
            END IF;
            SELECT s.provider_cleanup_attempt_count INTO attempts
            FROM andril_chat.live_stream_sessions s
            WHERE s.stream_id = in_stream_id AND NOT s.provider_cleanup_complete
              AND s.provider_cleanup_claim_until_utc IS NOT NULL
            FOR UPDATE;
            IF NOT FOUND THEN
                RETURN false;
            END IF;
            UPDATE andril_chat.live_stream_sessions
            SET provider_cleanup_complete = in_succeeded,
                provider_cleanup_claim_until_utc = NULL,
                provider_cleanup_next_attempt_utc = CASE WHEN in_succeeded THEN NULL ELSE
                    in_now + make_interval(secs => least(3600,
                        15 * (1 << least(greatest(attempts - 1, 0), 8)))) END
            WHERE stream_id = in_stream_id;
            RETURN FOUND;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.complete_live_stream_cleanup(uuid,boolean,timestamptz) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION IF EXISTS andril_chat.complete_live_stream_cleanup(uuid,boolean,timestamptz);
        DROP FUNCTION IF EXISTS andril_chat.claim_due_live_stream_cleanup(integer,timestamptz);
        ALTER TABLE andril_chat.live_stream_sessions
            DROP COLUMN IF EXISTS provider_cleanup_next_attempt_utc,
            DROP COLUMN IF EXISTS provider_cleanup_claim_until_utc,
            DROP COLUMN IF EXISTS provider_cleanup_attempt_count,
            DROP COLUMN IF EXISTS provider_cleanup_complete;
        """);
}
