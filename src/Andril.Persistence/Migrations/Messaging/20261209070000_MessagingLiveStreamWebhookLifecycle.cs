using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Messaging;

[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261209070000_MessagingLiveStreamWebhookLifecycle")]
public sealed class MessagingLiveStreamWebhookLifecycle : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION andril_chat.record_live_stream_webhook_event(
            in_event_id varchar,
            in_room_name varchar,
            in_event_kind varchar,
            in_participant_identity varchar,
            in_fingerprint varchar,
            in_now timestamptz)
        RETURNS boolean
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE
            stream_row andril_chat.live_stream_sessions%ROWTYPE;
            existing_event andril_chat.call_webhook_events%ROWTYPE;
            inserted boolean;
            participant_profile uuid;
        BEGIN
            IF in_event_id IS NULL OR btrim(in_event_id) = '' OR length(in_event_id) > 255
               OR in_room_name IS NULL OR in_room_name !~ '^andril-stream-[A-Za-z0-9_-]{1,112}$'
               OR in_event_kind IS NULL OR btrim(in_event_kind) = '' OR length(in_event_kind) > 64
               OR in_fingerprint IS NULL OR in_fingerprint !~ '^[0-9a-f]{64}$'
               OR in_now IS NULL OR NOT isfinite(in_now) THEN
                RETURN false;
            END IF;

            PERFORM pg_advisory_xact_lock(hashtextextended('andril.chat.live-stream-webhook:' || in_event_id, 0));
            SELECT * INTO existing_event
            FROM andril_chat.call_webhook_events
            WHERE provider_event_id = in_event_id;
            IF FOUND AND (existing_event.room_name IS DISTINCT FROM in_room_name
                OR existing_event.event_kind IS DISTINCT FROM in_event_kind
                OR existing_event.fingerprint IS DISTINCT FROM in_fingerprint) THEN
                RETURN false;
            END IF;

            SELECT * INTO stream_row
            FROM andril_chat.live_stream_sessions
            WHERE room_name = in_room_name
            FOR UPDATE;
            IF NOT FOUND THEN
                RETURN false;
            END IF;

            IF existing_event.provider_event_id IS NULL THEN
                inserted := andril_chat.record_call_webhook_event(
                    in_event_id, in_room_name, in_event_kind, in_fingerprint, in_now);
                IF NOT inserted THEN
                    SELECT * INTO existing_event
                    FROM andril_chat.call_webhook_events
                    WHERE provider_event_id = in_event_id;
                    IF existing_event.provider_event_id IS NULL
                       OR existing_event.room_name IS DISTINCT FROM in_room_name
                       OR existing_event.event_kind IS DISTINCT FROM in_event_kind
                       OR existing_event.fingerprint IS DISTINCT FROM in_fingerprint THEN
                        RETURN false;
                    END IF;
                END IF;
            ELSE
                inserted := false;
            END IF;

            IF in_event_kind = 'room_finished' AND stream_row.state IN ('pending', 'live') THEN
                UPDATE andril_chat.live_stream_sessions
                SET state = 'ended', ended_at_utc = in_now, version = version + 1
                WHERE stream_id = stream_row.stream_id AND state IN ('pending', 'live');
                UPDATE andril_chat.live_stream_participants
                SET revoked_at_utc = COALESCE(revoked_at_utc, in_now), version = version + 1
                WHERE stream_id = stream_row.stream_id AND revoked_at_utc IS NULL;
            ELSIF in_event_kind = 'participant_left'
                  AND in_participant_identity ~ '^[0-9a-fA-F]{32}$' THEN
                participant_profile := (
                    substring(in_participant_identity, 1, 8) || '-' ||
                    substring(in_participant_identity, 9, 4) || '-' ||
                    substring(in_participant_identity, 13, 4) || '-' ||
                    substring(in_participant_identity, 17, 4) || '-' ||
                    substring(in_participant_identity, 21, 12))::uuid;
                UPDATE andril_chat.live_stream_participants
                SET left_at_utc = in_now, version = version + 1
                WHERE stream_id = stream_row.stream_id AND profile_id = participant_profile
                  AND role = 'viewer' AND left_at_utc IS NULL AND revoked_at_utc IS NULL;
            END IF;

            RETURN inserted;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.record_live_stream_webhook_event(
            varchar,varchar,varchar,varchar,varchar,timestamptz) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION IF EXISTS andril_chat.record_live_stream_webhook_event(
            varchar,varchar,varchar,varchar,varchar,timestamptz);
        """);
}
