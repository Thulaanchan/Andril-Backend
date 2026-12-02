using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Messaging;

[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261203020000_MessagingReceiptsAndIdempotency")]
public partial class MessagingReceiptsAndIdempotency : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_chat");

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""

            CREATE OR REPLACE FUNCTION andril_chat.create_or_get_conversation(
                in_subject uuid,
                in_module text,
                in_conversation_id uuid,
                in_actor_profile uuid,
                in_peer_profile uuid)
                RETURNS boolean
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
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
                    WHERE p.id = in_peer_profile AND p.module = in_module AND l.state = 'active'
                ) THEN
                    RETURN false;
                END IF;

                -- Serialize first creation and retries before deciding whether the pair is immutable.
                PERFORM pg_advisory_xact_lock(hashtextextended(in_module || ':' || in_conversation_id::text, 0));
                IF EXISTS (SELECT 1 FROM andril_chat.conversations
                    WHERE module = in_module AND conversation_id = in_conversation_id) THEN
                    RETURN (SELECT count(*) = 2
                        AND bool_and(module_profile_id IN (in_actor_profile, in_peer_profile))
                        FROM andril_chat.conversation_participants
                        WHERE module = in_module AND conversation_id = in_conversation_id);
                END IF;

                INSERT INTO andril_chat.conversations(module, conversation_id)
                VALUES (in_module, in_conversation_id)
                ON CONFLICT DO NOTHING;

                INSERT INTO andril_chat.conversation_participants(module, conversation_id, module_profile_id)
                VALUES (in_module, in_conversation_id, in_actor_profile),
                       (in_module, in_conversation_id, in_peer_profile)
                ON CONFLICT DO NOTHING;

                RETURN EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants
                    WHERE module = in_module AND conversation_id = in_conversation_id AND module_profile_id = in_actor_profile
                ) AND EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants
                    WHERE module = in_module AND conversation_id = in_conversation_id AND module_profile_id = in_peer_profile
                );
            END;
            $$;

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
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
            BEGIN
                -- B03-T27: Reject any non-null MoodTone across Learning, Hobbies, and unapproved Social vocabulary.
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
                        AND m.text = in_text AND m.mood_tone IS NOT DISTINCT FROM in_mood_tone
                );
            END;
            $$;

            CREATE TABLE andril_chat.message_receipts (
                message_id uuid NOT NULL REFERENCES andril_chat.messages(message_id) ON DELETE NO ACTION,
                module varchar(16) NOT NULL,
                conversation_id uuid NOT NULL,
                recipient_module_profile_id uuid NOT NULL,
                delivered_at_utc timestamptz NOT NULL CHECK (isfinite(delivered_at_utc)),
                read_at_utc timestamptz NULL CHECK (read_at_utc IS NULL OR (isfinite(read_at_utc) AND read_at_utc >= delivered_at_utc)),
                PRIMARY KEY (message_id, recipient_module_profile_id),
                FOREIGN KEY (module, conversation_id, recipient_module_profile_id)
                    REFERENCES andril_chat.conversation_participants(module, conversation_id, module_profile_id)
            );
            REVOKE ALL ON andril_chat.message_receipts FROM PUBLIC;
            ALTER TABLE andril_chat.message_receipts ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_chat.message_receipts FORCE ROW LEVEL SECURITY;

            CREATE FUNCTION andril_chat.read_message(
                in_subject uuid, in_module text, in_conversation uuid, in_actor uuid, in_message uuid)
                RETURNS TABLE(message_id uuid, sender_module_profile_id uuid, text text, created_at_utc timestamptz)
                LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                SELECT m.message_id, m.sender_module_profile_id, m.text, m.created_at_utc
                FROM andril_chat.messages m
                WHERE m.message_id = in_message AND m.module = in_module AND m.conversation_id = in_conversation
                    AND andril_chat.participant_authorized(in_subject, in_module, in_actor) IS TRUE
                    AND EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                        WHERE p.module = in_module AND p.conversation_id = in_conversation AND p.module_profile_id = in_actor);
            $$;

            CREATE FUNCTION andril_chat.record_message_receipt(
                in_subject uuid, in_module text, in_conversation uuid, in_actor uuid, in_message uuid, in_read boolean)
                RETURNS boolean
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE observed_at timestamptz := statement_timestamp();
            BEGIN
                IF in_read IS NULL OR andril_chat.participant_authorized(in_subject, in_module, in_actor) IS NOT TRUE
                    OR NOT EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                        WHERE p.module = in_module AND p.conversation_id = in_conversation AND p.module_profile_id = in_actor)
                    OR NOT EXISTS (SELECT 1 FROM andril_chat.messages m
                        WHERE m.message_id = in_message AND m.module = in_module AND m.conversation_id = in_conversation
                            AND m.sender_module_profile_id <> in_actor) THEN
                    RETURN false;
                END IF;
                INSERT INTO andril_chat.message_receipts(
                    message_id, module, conversation_id, recipient_module_profile_id, delivered_at_utc, read_at_utc)
                VALUES (in_message, in_module, in_conversation, in_actor, observed_at,
                    CASE WHEN in_read THEN observed_at ELSE NULL END)
                ON CONFLICT (message_id, recipient_module_profile_id) DO UPDATE
                    SET read_at_utc = CASE WHEN in_read THEN
                        coalesce(andril_chat.message_receipts.read_at_utc,
                            greatest(andril_chat.message_receipts.delivered_at_utc, observed_at))
                        ELSE andril_chat.message_receipts.read_at_utc END;
                RETURN true;
            END;
            $$;

            CREATE FUNCTION andril_chat.read_message_receipts(
                in_subject uuid, in_module text, in_conversation uuid, in_actor uuid, in_message uuid)
                RETURNS TABLE(recipient_module_profile_id uuid, delivered_at_utc timestamptz, read_at_utc timestamptz)
                LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                SELECT r.recipient_module_profile_id, r.delivered_at_utc, r.read_at_utc
                FROM andril_chat.message_receipts r
                WHERE r.message_id = in_message AND r.module = in_module AND r.conversation_id = in_conversation
                    AND andril_chat.participant_authorized(in_subject, in_module, in_actor) IS TRUE
                    AND EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                        WHERE p.module = in_module AND p.conversation_id = in_conversation AND p.module_profile_id = in_actor)
                ORDER BY r.recipient_module_profile_id;
            $$;
            REVOKE ALL ON FUNCTION
                andril_chat.read_message(uuid, text, uuid, uuid, uuid),
                andril_chat.record_message_receipt(uuid, text, uuid, uuid, uuid, boolean),
                andril_chat.read_message_receipts(uuid, text, uuid, uuid, uuid)
                FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION andril_chat.read_message_receipts(uuid, text, uuid, uuid, uuid);
            DROP FUNCTION andril_chat.record_message_receipt(uuid, text, uuid, uuid, uuid, boolean);
            DROP FUNCTION andril_chat.read_message(uuid, text, uuid, uuid, uuid);
            DROP TABLE andril_chat.message_receipts;
            CREATE OR REPLACE FUNCTION andril_chat.create_or_get_conversation(
                in_subject uuid,
                in_module text,
                in_conversation_id uuid,
                in_actor_profile uuid,
                in_peer_profile uuid)
                RETURNS boolean
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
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
                    WHERE p.id = in_peer_profile AND p.module = in_module AND l.state = 'active'
                ) THEN
                    RETURN false;
                END IF;

                INSERT INTO andril_chat.conversations(module, conversation_id)
                VALUES (in_module, in_conversation_id)
                ON CONFLICT DO NOTHING;

                INSERT INTO andril_chat.conversation_participants(module, conversation_id, module_profile_id)
                VALUES (in_module, in_conversation_id, in_actor_profile),
                       (in_module, in_conversation_id, in_peer_profile)
                ON CONFLICT DO NOTHING;

                RETURN EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants
                    WHERE module = in_module AND conversation_id = in_conversation_id AND module_profile_id = in_actor_profile
                ) AND EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants
                    WHERE module = in_module AND conversation_id = in_conversation_id AND module_profile_id = in_peer_profile
                );
            END;
            $$;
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
                LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
            BEGIN
                -- B03-T27: Reject any non-null MoodTone across Learning, Hobbies, and unapproved Social vocabulary.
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
                );
            END;
            $$;
            """);
    }
}
