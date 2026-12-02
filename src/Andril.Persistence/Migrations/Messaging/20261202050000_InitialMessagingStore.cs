using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Messaging;

[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261202050000_InitialMessagingStore")]
public partial class InitialMessagingStore : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_chat");

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE SCHEMA IF NOT EXISTS andril_chat;
            REVOKE ALL ON SCHEMA andril_chat FROM PUBLIC;

            CREATE TABLE andril_chat.conversations (
                module character varying(16) NOT NULL CHECK (module IN ('learning', 'hobbies', 'social')),
                conversation_id uuid NOT NULL CHECK (conversation_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                CONSTRAINT pk_chat_conversations PRIMARY KEY (module, conversation_id)
            );

            CREATE TABLE andril_chat.conversation_participants (
                module character varying(16) NOT NULL CHECK (module IN ('learning', 'hobbies', 'social')),
                conversation_id uuid NOT NULL CHECK (conversation_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                module_profile_id uuid NOT NULL CHECK (module_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                CONSTRAINT pk_chat_conversation_participants PRIMARY KEY (module, conversation_id, module_profile_id),
                CONSTRAINT fk_chat_participants_conversation
                    FOREIGN KEY (module, conversation_id)
                    REFERENCES andril_chat.conversations (module, conversation_id) ON DELETE NO ACTION
            );

            CREATE INDEX ix_chat_participants_profile_conversation
                ON andril_chat.conversation_participants (module, module_profile_id, conversation_id);

            CREATE TABLE andril_chat.messages (
                message_id uuid NOT NULL CONSTRAINT pk_chat_messages PRIMARY KEY,
                module character varying(16) NOT NULL CHECK (module IN ('learning', 'hobbies', 'social')),
                conversation_id uuid NOT NULL CHECK (conversation_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                sender_module_profile_id uuid NOT NULL CHECK (sender_module_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                text text NOT NULL CHECK (length(btrim(text)) > 0),
                mood_tone text NULL CONSTRAINT ck_chat_message_mood_tone_pending CHECK (mood_tone IS NULL),
                created_at_utc timestamp with time zone NOT NULL CHECK (isfinite(created_at_utc)),
                CONSTRAINT fk_chat_messages_conversation
                    FOREIGN KEY (module, conversation_id)
                    REFERENCES andril_chat.conversations (module, conversation_id) ON DELETE NO ACTION,
                CONSTRAINT fk_chat_messages_sender
                    FOREIGN KEY (module, conversation_id, sender_module_profile_id)
                    REFERENCES andril_chat.conversation_participants (module, conversation_id, module_profile_id) ON DELETE NO ACTION
            );

            CREATE INDEX ix_chat_messages_history
                ON andril_chat.messages (module, conversation_id, created_at_utc DESC, message_id DESC);

            DO $$
            DECLARE tbl text;
            BEGIN
                FOREACH tbl IN ARRAY ARRAY['conversations', 'conversation_participants', 'messages']
                LOOP
                    EXECUTE format('REVOKE ALL ON andril_chat.%I FROM PUBLIC', tbl);
                    EXECUTE format('ALTER TABLE andril_chat.%I ENABLE ROW LEVEL SECURITY', tbl);
                    EXECUTE format('ALTER TABLE andril_chat.%I FORCE ROW LEVEL SECURITY', tbl);
                END LOOP;
            END;
            $$;

            CREATE POLICY chat_conversations_participant_select ON andril_chat.conversations
                FOR SELECT TO CURRENT_USER USING (
                    EXISTS (
                        SELECT 1 FROM andril_chat.conversation_participants p
                        WHERE p.module = module
                            AND p.conversation_id = conversation_id
                            AND p.module_profile_id = nullif(current_setting('andril.profile', true), '')::uuid
                    )
                );

            CREATE POLICY chat_participants_member_select ON andril_chat.conversation_participants
                FOR SELECT TO CURRENT_USER USING (
                    module = nullif(current_setting('andril.module', true), '')
                    AND EXISTS (
                        SELECT 1 FROM andril_chat.conversation_participants self
                        WHERE self.module = module
                            AND self.conversation_id = conversation_id
                            AND self.module_profile_id = nullif(current_setting('andril.profile', true), '')::uuid
                    )
                );

            CREATE POLICY chat_messages_participant_select ON andril_chat.messages
                FOR SELECT TO CURRENT_USER USING (
                    module = nullif(current_setting('andril.module', true), '')
                    AND EXISTS (
                        SELECT 1 FROM andril_chat.conversation_participants p
                        WHERE p.module = module
                            AND p.conversation_id = conversation_id
                            AND p.module_profile_id = nullif(current_setting('andril.profile', true), '')::uuid
                    )
                );

            CREATE FUNCTION andril_chat.participant_authorized(
                in_subject uuid,
                in_module text,
                in_profile uuid)
                RETURNS boolean
                LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                SELECT in_module IN ('learning', 'hobbies', 'social')
                    AND EXISTS (
                        SELECT 1
                        FROM andril_identity.accounts a
                        JOIN andril_identity.private_module_profiles p ON p.account_id = a.id
                        JOIN andril_identity.account_module_lifecycles l ON l.account_id = a.id AND l.module = p.module
                        LEFT JOIN andril_identity.account_owner_states o ON o.account_id = a.id
                        WHERE a.supabase_user_id = in_subject
                            AND p.id = in_profile
                            AND p.module = in_module
                            AND l.state = 'active'
                            AND coalesce(o.state, 'Active') = 'Active'
                    );
            $$;

            CREATE FUNCTION andril_chat.create_or_get_conversation(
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

            CREATE FUNCTION andril_chat.append_message(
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

            CREATE FUNCTION andril_chat.read_messages(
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
                LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
            BEGIN
                IF in_limit < 1 OR in_limit > 100
                    OR andril_chat.participant_authorized(in_subject, in_module, in_actor_profile) IS NOT TRUE
                    OR NOT EXISTS (
                        SELECT 1 FROM andril_chat.conversation_participants p
                        WHERE p.module = in_module AND p.conversation_id = in_conversation_id AND p.module_profile_id = in_actor_profile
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
            $$;

            REVOKE ALL ON FUNCTION
                andril_chat.participant_authorized(uuid, text, uuid),
                andril_chat.create_or_get_conversation(uuid, text, uuid, uuid, uuid),
                andril_chat.append_message(uuid, uuid, text, uuid, uuid, text, text, timestamp with time zone),
                andril_chat.read_messages(uuid, text, uuid, uuid, integer)
                FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_chat.read_messages(uuid, text, uuid, uuid, integer);
            DROP FUNCTION IF EXISTS andril_chat.append_message(uuid, uuid, text, uuid, uuid, text, text, timestamp with time zone);
            DROP FUNCTION IF EXISTS andril_chat.create_or_get_conversation(uuid, text, uuid, uuid, uuid);
            DROP FUNCTION IF EXISTS andril_chat.participant_authorized(uuid, text, uuid);
            DROP TABLE IF EXISTS andril_chat.messages;
            DROP TABLE IF EXISTS andril_chat.conversation_participants;
            DROP TABLE IF EXISTS andril_chat.conversations;
            """);
    }
}
