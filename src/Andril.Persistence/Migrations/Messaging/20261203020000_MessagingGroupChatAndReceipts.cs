using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Messaging;

/// <summary>
/// Additive <c>andril_chat</c> migration (<c>B05-T11</c>, <c>B05-T12</c>, <c>B05-T14</c>) adding
/// group conversation synchronization, durable message delivery/read receipts, canonical idempotency,
/// cursor pagination, and LiveKit call session / webhook replay persistence under
/// <c>FORCE ROW LEVEL SECURITY</c> and <c>SECURITY DEFINER</c> helpers while keeping
/// <see cref="MessagingStoreDbContext"/> clean.
/// </summary>
[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261203020000_MessagingGroupChatAndReceipts")]
public partial class MessagingGroupChatAndReceipts : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_chat");

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE andril_chat.conversations
                ADD COLUMN conversation_kind character varying(24) COLLATE "C" NOT NULL DEFAULT 'direct'
                    CHECK (conversation_kind IN ('direct', 'group')),
                ADD COLUMN group_id uuid NULL;

            CREATE UNIQUE INDEX uq_chat_conversations_group_scope
                ON andril_chat.conversations(module, group_id)
                WHERE group_id IS NOT NULL;

            ALTER TABLE andril_chat.conversation_participants
                ADD COLUMN is_active boolean NOT NULL DEFAULT true;

            CREATE TABLE andril_chat.message_receipts (
                message_id uuid NOT NULL
                    REFERENCES andril_chat.messages(message_id) ON DELETE RESTRICT,
                module character varying(16) COLLATE "C" NOT NULL
                    CHECK (module IN ('learning', 'hobbies', 'social')),
                conversation_id uuid NOT NULL
                    CHECK (conversation_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                reader_profile_id uuid NOT NULL
                    CHECK (reader_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                receipt_kind character varying(16) COLLATE "C" NOT NULL
                    CHECK (receipt_kind IN ('delivered', 'read')),
                recorded_at_utc timestamptz NOT NULL CHECK (isfinite(recorded_at_utc)),
                CONSTRAINT pk_chat_message_receipts PRIMARY KEY (message_id, reader_profile_id, receipt_kind),
                CONSTRAINT fk_chat_message_receipts_participant FOREIGN KEY (module, conversation_id, reader_profile_id)
                    REFERENCES andril_chat.conversation_participants(module, conversation_id, module_profile_id)
                    ON DELETE RESTRICT
            );

            CREATE INDEX ix_chat_message_receipts_conv_reader
                ON andril_chat.message_receipts(module, conversation_id, reader_profile_id, receipt_kind);

            REVOKE ALL ON andril_chat.message_receipts FROM PUBLIC;
            ALTER TABLE andril_chat.message_receipts ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_chat.message_receipts FORCE ROW LEVEL SECURITY;
            CREATE POLICY chat_message_receipts_scope ON andril_chat.message_receipts
                FOR SELECT TO CURRENT_USER USING (
                    module = nullif(current_setting('andril.module', true), '')
                    AND EXISTS (
                        SELECT 1 FROM andril_chat.conversation_participants p
                        WHERE p.module = module
                          AND p.conversation_id = conversation_id
                          AND p.module_profile_id = nullif(current_setting('andril.profile', true), '')::uuid
                          AND p.is_active
                    )
                );

            CREATE TABLE andril_chat.call_sessions (
                call_id uuid PRIMARY KEY
                    CHECK (call_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                module character varying(16) COLLATE "C" NOT NULL
                    CHECK (module IN ('learning', 'hobbies', 'social')),
                conversation_id uuid NOT NULL
                    CHECK (conversation_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                call_type character varying(16) COLLATE "C" NOT NULL
                    CHECK (call_type IN ('audio', 'video')),
                room_name character varying(128) COLLATE "C" NOT NULL UNIQUE
                    CHECK (btrim(room_name) <> ''),
                caller_subject_id uuid NOT NULL
                    CHECK (caller_subject_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                caller_profile_id uuid NOT NULL
                    CHECK (caller_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                callee_profile_id uuid NOT NULL
                    CHECK (callee_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                status character varying(24) COLLATE "C" NOT NULL
                    CHECK (status IN ('initiated', 'ringing', 'accepted', 'connecting', 'active', 'ended', 'rejected', 'cancelled', 'missed', 'failed', 'disconnected')),
                version bigint NOT NULL CHECK (version >= 1),
                created_at_utc timestamptz NOT NULL CHECK (isfinite(created_at_utc)),
                updated_at_utc timestamptz NOT NULL CHECK (isfinite(updated_at_utc) AND updated_at_utc >= created_at_utc),
                CONSTRAINT fk_chat_call_conversation FOREIGN KEY (module, conversation_id)
                    REFERENCES andril_chat.conversations(module, conversation_id) ON DELETE RESTRICT
            );

            REVOKE ALL ON andril_chat.call_sessions FROM PUBLIC;
            ALTER TABLE andril_chat.call_sessions ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_chat.call_sessions FORCE ROW LEVEL SECURITY;
            CREATE POLICY chat_call_sessions_owner ON andril_chat.call_sessions
                TO CURRENT_USER USING (true) WITH CHECK (true);

            CREATE TABLE andril_chat.call_webhook_events (
                provider_event_id character varying(128) COLLATE "C" PRIMARY KEY
                    CHECK (btrim(provider_event_id) <> ''),
                room_name character varying(128) COLLATE "C" NOT NULL
                    CHECK (btrim(room_name) <> ''),
                event_kind character varying(32) COLLATE "C" NOT NULL,
                fingerprint character varying(128) COLLATE "C" NOT NULL,
                recorded_at_utc timestamptz NOT NULL CHECK (isfinite(recorded_at_utc))
            );

            REVOKE ALL ON andril_chat.call_webhook_events FROM PUBLIC;
            ALTER TABLE andril_chat.call_webhook_events ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_chat.call_webhook_events FORCE ROW LEVEL SECURITY;
            CREATE POLICY chat_call_webhooks_owner ON andril_chat.call_webhook_events
                TO CURRENT_USER USING (true) WITH CHECK (true);

            CREATE OR REPLACE FUNCTION andril_chat.create_or_get_conversation(
                in_subject uuid,
                in_module text,
                in_conversation_id uuid,
                in_actor_profile uuid,
                in_peer_profile uuid)
                RETURNS boolean
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF in_actor_profile = in_peer_profile
                    OR in_conversation_id = '00000000-0000-0000-0000-000000000000'::uuid
                    OR andril_chat.participant_authorized(in_subject, in_module, in_actor_profile) IS NOT TRUE THEN
                    RETURN false;
                END IF;

                IF NOT EXISTS (
                    SELECT 1
                    FROM andril_identity.private_module_profiles p
                    JOIN andril_identity.account_module_lifecycles l ON l.account_id = p.account_id AND l.module = p.module
                    LEFT JOIN andril_identity.account_owner_states o ON o.account_id = p.account_id
                    WHERE p.id = in_peer_profile
                      AND p.module = in_module
                      AND l.state = 'active'
                      AND coalesce(o.state, 'Active') = 'Active'
                ) THEN
                    RETURN false;
                END IF;

                PERFORM pg_advisory_xact_lock(hashtextextended(in_module || ':' || in_conversation_id::text, 0));

                IF EXISTS (
                    SELECT 1 FROM andril_chat.conversations c
                    WHERE c.module = in_module AND c.conversation_id = in_conversation_id
                ) THEN
                    RETURN EXISTS (
                        SELECT 1 FROM andril_chat.conversations c
                        WHERE c.module = in_module
                          AND c.conversation_id = in_conversation_id
                          AND c.conversation_kind = 'direct'
                    ) AND (
                        SELECT count(*) = 2
                           AND bool_and(cp.is_active AND cp.module_profile_id IN (in_actor_profile, in_peer_profile))
                        FROM andril_chat.conversation_participants cp
                        WHERE cp.module = in_module AND cp.conversation_id = in_conversation_id
                    );
                END IF;

                INSERT INTO andril_chat.conversations(module, conversation_id, conversation_kind, group_id)
                VALUES (in_module, in_conversation_id, 'direct', NULL)
                ON CONFLICT DO NOTHING;

                INSERT INTO andril_chat.conversation_participants(module, conversation_id, module_profile_id, is_active)
                VALUES (in_module, in_conversation_id, in_actor_profile, true),
                       (in_module, in_conversation_id, in_peer_profile, true)
                ON CONFLICT DO NOTHING;

                RETURN EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants
                    WHERE module = in_module AND conversation_id = in_conversation_id AND module_profile_id = in_actor_profile AND is_active
                ) AND EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants
                    WHERE module = in_module AND conversation_id = in_conversation_id AND module_profile_id = in_peer_profile AND is_active
                );
            END;
            $fn$;

            CREATE OR REPLACE FUNCTION andril_chat.append_message(
                in_subject uuid,
                in_message_id uuid,
                in_module text,
                in_conversation_id uuid,
                in_sender_profile uuid,
                in_text text,
                in_mood_tone text,
                in_created_at_utc timestamp with time zone)
                RETURNS boolean
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF in_mood_tone IS NOT NULL OR in_text IS NULL OR length(btrim(in_text)) = 0 THEN
                    RETURN false;
                END IF;

                IF andril_chat.participant_authorized(in_subject, in_module, in_sender_profile) IS NOT TRUE THEN
                    RETURN false;
                END IF;

                IF NOT EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module = in_module
                        AND p.conversation_id = in_conversation_id
                        AND p.module_profile_id = in_sender_profile
                        AND p.is_active
                ) THEN
                    RETURN false;
                END IF;

                INSERT INTO andril_chat.messages(
                    message_id, module, conversation_id, sender_module_profile_id, text, mood_tone, created_at_utc)
                VALUES (
                    in_message_id, in_module, in_conversation_id, in_sender_profile, in_text, NULL, in_created_at_utc)
                ON CONFLICT (message_id) DO NOTHING;

                RETURN EXISTS (
                    SELECT 1 FROM andril_chat.messages m
                    WHERE m.message_id = in_message_id
                        AND m.module = in_module
                        AND m.conversation_id = in_conversation_id
                        AND m.sender_module_profile_id = in_sender_profile
                        AND m.text = in_text
                        AND m.mood_tone IS NOT DISTINCT FROM in_mood_tone
                );
            END;
            $fn$;

            CREATE FUNCTION andril_chat.read_message(
                in_subject uuid,
                in_module text,
                in_conversation_id uuid,
                in_actor_profile uuid,
                in_message_id uuid)
                RETURNS TABLE(
                    message_id uuid,
                    sender_module_profile_id uuid,
                    text text,
                    created_at_utc timestamp with time zone)
                LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
                SELECT m.message_id, m.sender_module_profile_id, m.text, m.created_at_utc
                FROM andril_chat.messages m
                WHERE m.message_id = in_message_id
                  AND m.module = in_module
                  AND m.conversation_id = in_conversation_id
                  AND andril_chat.participant_authorized(in_subject, in_module, in_actor_profile) IS TRUE
                  AND EXISTS (
                      SELECT 1 FROM andril_chat.conversation_participants p
                      WHERE p.module = in_module
                        AND p.conversation_id = in_conversation_id
                        AND p.module_profile_id = in_actor_profile
                        AND p.is_active
                  );
            $fn$;
            REVOKE ALL ON FUNCTION andril_chat.read_message(uuid, text, uuid, uuid, uuid) FROM PUBLIC;

            CREATE OR REPLACE FUNCTION andril_chat.read_messages(
                in_subject uuid,
                in_module text,
                in_conversation_id uuid,
                in_actor_profile uuid,
                in_limit integer)
                RETURNS TABLE(
                    message_id uuid,
                    sender_module_profile_id uuid,
                    text text,
                    created_at_utc timestamp with time zone)
                LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF in_limit < 1 OR in_limit > 100
                    OR andril_chat.participant_authorized(in_subject, in_module, in_actor_profile) IS NOT TRUE
                    OR NOT EXISTS (
                        SELECT 1 FROM andril_chat.conversation_participants p
                        WHERE p.module = in_module
                          AND p.conversation_id = in_conversation_id
                          AND p.module_profile_id = in_actor_profile
                          AND p.is_active
                    ) THEN
                    RETURN;
                END IF;

                RETURN QUERY
                SELECT m.message_id, m.sender_module_profile_id, m.text, m.created_at_utc
                FROM andril_chat.messages m
                WHERE m.module = in_module AND m.conversation_id = in_conversation_id
                ORDER BY m.created_at_utc DESC, m.message_id DESC
                LIMIT in_limit;
            END;
            $fn$;

            CREATE FUNCTION andril_chat.list_conversations(
                in_subject_id uuid,
                in_module varchar,
                in_actor_profile uuid,
                in_limit integer)
            RETURNS TABLE(
                conversation_id uuid,
                conversation_kind character varying,
                group_id uuid,
                last_message_at_utc timestamptz,
                unread_count bigint)
            LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            DECLARE
                bounded integer;
            BEGIN
                IF in_subject_id IS NULL OR in_actor_profile IS NULL OR in_module NOT IN ('learning', 'hobbies', 'social') THEN
                    RETURN;
                END IF;

                IF andril_chat.participant_authorized(in_subject_id, in_module, in_actor_profile) IS NOT TRUE THEN
                    RETURN;
                END IF;

                bounded := LEAST(GREATEST(COALESCE(in_limit, 50), 1), 100);

                RETURN QUERY
                SELECT
                    c.conversation_id,
                    c.conversation_kind,
                    c.group_id,
                    MAX(m.created_at_utc) AS last_message_at_utc,
                    COUNT(m.message_id) FILTER (
                        WHERE m.sender_module_profile_id <> in_actor_profile
                          AND NOT EXISTS (
                              SELECT 1 FROM andril_chat.message_receipts r
                              WHERE r.message_id = m.message_id
                                AND r.reader_profile_id = in_actor_profile
                                AND r.receipt_kind = 'read'
                          )
                    ) AS unread_count
                FROM andril_chat.conversations c
                JOIN andril_chat.conversation_participants cp
                  ON cp.module = c.module
                 AND cp.conversation_id = c.conversation_id
                 AND cp.module_profile_id = in_actor_profile
                 AND cp.is_active
                LEFT JOIN andril_chat.messages m
                  ON m.module = c.module AND m.conversation_id = c.conversation_id
                WHERE c.module = in_module
                GROUP BY c.conversation_id, c.conversation_kind, c.group_id
                ORDER BY COALESCE(MAX(m.created_at_utc), '-infinity'::timestamptz) DESC, c.conversation_id
                LIMIT bounded;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_chat.list_conversations(uuid, varchar, uuid, integer) FROM PUBLIC;

            CREATE FUNCTION andril_chat.create_or_sync_group_conversation(
                in_subject_id uuid,
                in_module varchar,
                in_conversation_id uuid,
                in_group_id uuid,
                in_actor_profile uuid)
            RETURNS uuid
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            DECLARE
                resolved_conv uuid;
            BEGIN
                IF in_subject_id IS NULL
                   OR in_conversation_id IS NULL OR in_conversation_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR in_group_id IS NULL OR in_group_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR in_actor_profile IS NULL OR in_actor_profile = '00000000-0000-0000-0000-000000000000'::uuid
                   OR in_module NOT IN ('learning', 'hobbies', 'social') THEN
                    RETURN NULL;
                END IF;

                IF andril_chat.participant_authorized(in_subject_id, in_module, in_actor_profile) IS NOT TRUE THEN
                    RETURN NULL;
                END IF;

                IF NOT EXISTS (
                    SELECT 1
                    FROM andril_groups.groups g
                    JOIN andril_groups.memberships gm
                      ON gm.group_id = g.id AND gm.module = g.module AND gm.profile_id = in_actor_profile
                    WHERE g.id = in_group_id
                      AND g.module = in_module
                      AND g.is_active
                      AND gm.departed_at_utc IS NULL
                      AND (to_regprocedure('andril_groups.profile_is_restricted(uuid,text)') IS NULL
                           OR NOT andril_groups.profile_is_restricted(in_actor_profile, in_module))
                ) THEN
                    RETURN NULL;
                END IF;

                PERFORM pg_advisory_xact_lock(hashtextextended(in_module || ':group:' || in_group_id::text, 0));

                SELECT c.conversation_id INTO resolved_conv
                FROM andril_chat.conversations c
                WHERE c.module = in_module AND c.group_id = in_group_id;

                IF resolved_conv IS NULL THEN
                    IF EXISTS (
                        SELECT 1 FROM andril_chat.conversations c
                        WHERE c.module = in_module AND c.conversation_id = in_conversation_id AND c.conversation_kind <> 'group'
                    ) THEN
                        RETURN NULL;
                    END IF;

                    INSERT INTO andril_chat.conversations(module, conversation_id, conversation_kind, group_id)
                    VALUES (in_module, in_conversation_id, 'group', in_group_id)
                    ON CONFLICT (module, group_id) WHERE group_id IS NOT NULL DO NOTHING;

                    SELECT c.conversation_id INTO resolved_conv
                    FROM andril_chat.conversations c
                    WHERE c.module = in_module AND c.group_id = in_group_id;
                END IF;

                IF resolved_conv IS NULL THEN
                    RETURN NULL;
                END IF;

                INSERT INTO andril_chat.conversation_participants(module, conversation_id, module_profile_id, is_active)
                SELECT gm.module, resolved_conv, gm.profile_id, true
                FROM andril_groups.memberships gm
                WHERE gm.group_id = in_group_id AND gm.module = in_module AND gm.departed_at_utc IS NULL
                ON CONFLICT (module, conversation_id, module_profile_id) DO UPDATE SET is_active = true;

                UPDATE andril_chat.conversation_participants cp
                   SET is_active = false
                 WHERE cp.module = in_module
                   AND cp.conversation_id = resolved_conv
                   AND cp.is_active
                   AND NOT EXISTS (
                       SELECT 1 FROM andril_groups.memberships gm
                       WHERE gm.group_id = in_group_id
                         AND gm.module = in_module
                         AND gm.profile_id = cp.module_profile_id
                         AND gm.departed_at_utc IS NULL
                   );

                RETURN resolved_conv;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_chat.create_or_sync_group_conversation(uuid, varchar, uuid, uuid, uuid) FROM PUBLIC;

            CREATE FUNCTION andril_chat.read_messages_before(
                in_subject_id uuid,
                in_module varchar,
                in_conversation_id uuid,
                in_actor_profile uuid,
                in_before_utc timestamptz,
                in_limit integer)
            RETURNS TABLE(
                message_id uuid,
                sender_module_profile_id uuid,
                text text,
                created_at_utc timestamptz)
            LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            DECLARE
                bounded integer;
            BEGIN
                IF in_subject_id IS NULL OR in_conversation_id IS NULL OR in_actor_profile IS NULL OR in_module NOT IN ('learning', 'hobbies', 'social') THEN
                    RETURN;
                END IF;

                IF andril_chat.participant_authorized(in_subject_id, in_module, in_actor_profile) IS NOT TRUE
                   OR NOT EXISTS (
                       SELECT 1 FROM andril_chat.conversation_participants cp
                       WHERE cp.module = in_module
                         AND cp.conversation_id = in_conversation_id
                         AND cp.module_profile_id = in_actor_profile
                         AND cp.is_active
                   ) THEN
                    RETURN;
                END IF;

                bounded := LEAST(GREATEST(COALESCE(in_limit, 50), 1), 100);

                RETURN QUERY
                SELECT m.message_id, m.sender_module_profile_id, m.text, m.created_at_utc
                FROM andril_chat.messages m
                WHERE m.module = in_module
                  AND m.conversation_id = in_conversation_id
                  AND (in_before_utc IS NULL OR m.created_at_utc < in_before_utc)
                ORDER BY m.created_at_utc DESC, m.message_id DESC
                LIMIT bounded;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_chat.read_messages_before(uuid, varchar, uuid, uuid, timestamptz, integer) FROM PUBLIC;

            CREATE FUNCTION andril_chat.record_message_receipt(
                in_subject_id uuid,
                in_module varchar,
                in_conversation_id uuid,
                in_actor_profile uuid,
                in_message_id uuid,
                in_receipt_kind varchar,
                in_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF in_subject_id IS NULL OR in_conversation_id IS NULL OR in_actor_profile IS NULL OR in_message_id IS NULL
                   OR in_module NOT IN ('learning', 'hobbies', 'social')
                   OR in_receipt_kind NOT IN ('delivered', 'read')
                   OR in_now IS NULL OR NOT isfinite(in_now) THEN
                    RETURN false;
                END IF;

                IF andril_chat.participant_authorized(in_subject_id, in_module, in_actor_profile) IS NOT TRUE THEN
                    RETURN false;
                END IF;

                IF NOT EXISTS (
                    SELECT 1
                    FROM andril_chat.conversation_participants cp
                    JOIN andril_chat.messages m
                      ON m.message_id = in_message_id
                     AND m.module = cp.module
                     AND m.conversation_id = cp.conversation_id
                    WHERE cp.module = in_module
                      AND cp.conversation_id = in_conversation_id
                      AND cp.module_profile_id = in_actor_profile
                      AND cp.is_active
                      AND m.sender_module_profile_id <> in_actor_profile
                ) THEN
                    RETURN false;
                END IF;

                -- Read implies delivered; preserve first recorded timestamps and never regress.
                INSERT INTO andril_chat.message_receipts(message_id, module, conversation_id, reader_profile_id, receipt_kind, recorded_at_utc)
                VALUES (in_message_id, in_module, in_conversation_id, in_actor_profile, 'delivered', in_now)
                ON CONFLICT (message_id, reader_profile_id, receipt_kind) DO NOTHING;

                IF in_receipt_kind = 'read' THEN
                    INSERT INTO andril_chat.message_receipts(message_id, module, conversation_id, reader_profile_id, receipt_kind, recorded_at_utc)
                    VALUES (in_message_id, in_module, in_conversation_id, in_actor_profile, 'read', in_now)
                    ON CONFLICT (message_id, reader_profile_id, receipt_kind) DO NOTHING;
                END IF;

                RETURN true;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_chat.record_message_receipt(uuid, varchar, uuid, uuid, uuid, varchar, timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_chat.read_message_receipts(
                in_subject_id uuid,
                in_module varchar,
                in_conversation_id uuid,
                in_actor_profile uuid,
                in_message_id uuid)
            RETURNS TABLE(
                reader_profile_id uuid,
                delivered_at_utc timestamptz,
                read_at_utc timestamptz)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
                SELECT r.reader_profile_id,
                       MIN(r.recorded_at_utc) FILTER (WHERE r.receipt_kind = 'delivered') AS delivered_at_utc,
                       MIN(r.recorded_at_utc) FILTER (WHERE r.receipt_kind = 'read') AS read_at_utc
                FROM andril_chat.message_receipts r
                WHERE r.message_id = in_message_id
                  AND r.module = in_module
                  AND r.conversation_id = in_conversation_id
                  AND andril_chat.participant_authorized(in_subject_id, in_module, in_actor_profile) IS TRUE
                  AND EXISTS (
                      SELECT 1 FROM andril_chat.conversation_participants cp
                      WHERE cp.module = in_module
                        AND cp.conversation_id = in_conversation_id
                        AND cp.module_profile_id = in_actor_profile
                        AND cp.is_active
                  )
                GROUP BY r.reader_profile_id
                ORDER BY r.reader_profile_id;
            $fn$;
            REVOKE ALL ON FUNCTION andril_chat.read_message_receipts(uuid, varchar, uuid, uuid, uuid) FROM PUBLIC;

            CREATE FUNCTION andril_chat.create_call_session(
                in_call_id uuid,
                in_module varchar,
                in_conversation_id uuid,
                in_call_type varchar,
                in_room_name varchar,
                in_caller_subject uuid,
                in_caller_profile uuid,
                in_callee_profile uuid,
                in_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF in_call_id IS NULL OR in_conversation_id IS NULL OR in_caller_subject IS NULL
                   OR in_caller_profile IS NULL OR in_callee_profile IS NULL OR in_caller_profile = in_callee_profile
                   OR in_module NOT IN ('learning', 'hobbies', 'social')
                   OR in_call_type NOT IN ('audio', 'video')
                   OR in_room_name IS NULL OR btrim(in_room_name) = ''
                   OR in_now IS NULL OR NOT isfinite(in_now) THEN
                    RETURN false;
                END IF;

                IF andril_chat.participant_authorized(in_caller_subject, in_module, in_caller_profile) IS NOT TRUE THEN
                    RETURN false;
                END IF;

                IF NOT EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants cp
                    WHERE cp.module = in_module AND cp.conversation_id = in_conversation_id AND cp.module_profile_id = in_caller_profile AND cp.is_active
                ) OR NOT EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants cp
                    WHERE cp.module = in_module AND cp.conversation_id = in_conversation_id AND cp.module_profile_id = in_callee_profile AND cp.is_active
                ) THEN
                    RETURN false;
                END IF;

                INSERT INTO andril_chat.call_sessions(
                    call_id, module, conversation_id, call_type, room_name,
                    caller_subject_id, caller_profile_id, callee_profile_id, status, version, created_at_utc, updated_at_utc)
                VALUES (
                    in_call_id, in_module, in_conversation_id, in_call_type, btrim(in_room_name),
                    in_caller_subject, in_caller_profile, in_callee_profile, 'initiated', 1, in_now, in_now)
                ON CONFLICT (call_id) DO NOTHING;

                RETURN FOUND;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_chat.create_call_session(uuid, varchar, uuid, varchar, varchar, uuid, uuid, uuid, timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_chat.read_call_session(
                in_subject_id uuid,
                in_module varchar,
                in_call_id uuid,
                in_actor_profile uuid)
            RETURNS TABLE(
                call_id uuid,
                conversation_id uuid,
                call_type character varying,
                room_name character varying,
                caller_profile_id uuid,
                callee_profile_id uuid,
                status character varying,
                version bigint,
                updated_at_utc timestamptz)
            LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF in_subject_id IS NULL OR in_call_id IS NULL OR in_actor_profile IS NULL OR in_module NOT IN ('learning', 'hobbies', 'social') THEN
                    RETURN;
                END IF;

                IF andril_chat.participant_authorized(in_subject_id, in_module, in_actor_profile) IS NOT TRUE THEN
                    RETURN;
                END IF;

                RETURN QUERY
                SELECT cs.call_id, cs.conversation_id, cs.call_type, cs.room_name,
                       cs.caller_profile_id, cs.callee_profile_id, cs.status, cs.version, cs.updated_at_utc
                FROM andril_chat.call_sessions cs
                WHERE cs.call_id = in_call_id
                  AND cs.module = in_module
                  AND in_actor_profile IN (cs.caller_profile_id, cs.callee_profile_id);
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_chat.read_call_session(uuid, varchar, uuid, uuid) FROM PUBLIC;

            CREATE FUNCTION andril_chat.transition_call_session(
                in_call_id uuid,
                in_expected_version bigint,
                in_next_status varchar,
                in_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF in_call_id IS NULL OR in_expected_version < 1 OR in_now IS NULL OR NOT isfinite(in_now)
                   OR in_next_status NOT IN ('ringing', 'accepted', 'connecting', 'active', 'ended', 'rejected', 'cancelled', 'missed', 'failed', 'disconnected') THEN
                    RETURN false;
                END IF;

                UPDATE andril_chat.call_sessions
                   SET status = in_next_status,
                       version = version + 1,
                       updated_at_utc = GREATEST(updated_at_utc, in_now)
                 WHERE call_id = in_call_id
                   AND version = in_expected_version
                   AND (
                       (status = 'initiated' AND in_next_status IN ('ringing', 'cancelled', 'failed', 'ended'))
                    OR (status = 'ringing' AND in_next_status IN ('accepted', 'rejected', 'cancelled', 'missed', 'ended', 'failed'))
                    OR (status = 'accepted' AND in_next_status IN ('connecting', 'active', 'ended', 'failed'))
                    OR (status = 'connecting' AND in_next_status IN ('active', 'disconnected', 'ended', 'failed'))
                    OR (status = 'active' AND in_next_status IN ('disconnected', 'ended', 'failed'))
                    OR (status = 'disconnected' AND in_next_status IN ('connecting', 'active', 'ended', 'failed'))
                   );

                RETURN FOUND;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_chat.transition_call_session(uuid, bigint, varchar, timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_chat.record_call_webhook_event(
                in_provider_event_id varchar,
                in_room_name varchar,
                in_kind varchar,
                in_fingerprint varchar,
                in_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF in_provider_event_id IS NULL OR btrim(in_provider_event_id) = ''
                   OR in_room_name IS NULL OR btrim(in_room_name) = ''
                   OR in_fingerprint IS NULL OR btrim(in_fingerprint) = ''
                   OR in_now IS NULL OR NOT isfinite(in_now) THEN
                    RETURN false;
                END IF;

                INSERT INTO andril_chat.call_webhook_events(provider_event_id, room_name, event_kind, fingerprint, recorded_at_utc)
                VALUES (btrim(in_provider_event_id), btrim(in_room_name), COALESCE(in_kind, 'unknown'), btrim(in_fingerprint), in_now)
                ON CONFLICT (provider_event_id) DO NOTHING;

                RETURN FOUND;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_chat.record_call_webhook_event(varchar, varchar, varchar, varchar, timestamptz) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_chat.record_call_webhook_event(varchar, varchar, varchar, varchar, timestamptz);
            DROP FUNCTION IF EXISTS andril_chat.transition_call_session(uuid, bigint, varchar, timestamptz);
            DROP FUNCTION IF EXISTS andril_chat.read_call_session(uuid, varchar, uuid, uuid);
            DROP FUNCTION IF EXISTS andril_chat.create_call_session(uuid, varchar, uuid, varchar, varchar, uuid, uuid, uuid, timestamptz);
            DROP FUNCTION IF EXISTS andril_chat.read_message_receipts(uuid, varchar, uuid, uuid, uuid);
            DROP FUNCTION IF EXISTS andril_chat.record_message_receipt(uuid, varchar, uuid, uuid, uuid, varchar, timestamptz);
            DROP FUNCTION IF EXISTS andril_chat.read_messages_before(uuid, varchar, uuid, uuid, timestamptz, integer);
            DROP FUNCTION IF EXISTS andril_chat.create_or_sync_group_conversation(uuid, varchar, uuid, uuid, uuid);
            DROP FUNCTION IF EXISTS andril_chat.list_conversations(uuid, varchar, uuid, integer);
            DROP FUNCTION IF EXISTS andril_chat.read_message(uuid, text, uuid, uuid, uuid);
            DROP TABLE IF EXISTS andril_chat.call_webhook_events;
            DROP TABLE IF EXISTS andril_chat.call_sessions;
            DROP TABLE IF EXISTS andril_chat.message_receipts;
            ALTER TABLE andril_chat.conversation_participants
                DROP COLUMN IF EXISTS is_active;
            DROP INDEX IF EXISTS andril_chat.uq_chat_conversations_group_scope;
            ALTER TABLE andril_chat.conversations
                DROP COLUMN IF EXISTS group_id,
                DROP COLUMN IF EXISTS conversation_kind;
            """);
    }
}
