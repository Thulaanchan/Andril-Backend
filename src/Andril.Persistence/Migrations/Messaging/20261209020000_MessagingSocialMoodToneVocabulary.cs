using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Messaging;

[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261209020000_MessagingSocialMoodToneVocabulary")]
public sealed class MessagingSocialMoodToneVocabulary : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE andril_chat.messages
            DROP CONSTRAINT ck_chat_message_mood_tone_pending;
        ALTER TABLE andril_chat.messages
            ADD CONSTRAINT ck_chat_message_mood_tone_social
            CHECK (mood_tone IS NULL OR module = 'social');

        CREATE TABLE andril_chat.social_mood_tone_vocabulary (
            tone text PRIMARY KEY,
            enabled boolean NOT NULL DEFAULT true,
            CONSTRAINT ck_social_mood_tone_nonblank CHECK (length(btrim(tone)) > 0)
        );
        REVOKE ALL ON TABLE andril_chat.social_mood_tone_vocabulary FROM PUBLIC;
        ALTER TABLE andril_chat.social_mood_tone_vocabulary ENABLE ROW LEVEL SECURITY;

        CREATE FUNCTION andril_chat.social_mood_tone_allowed(
            in_module text, in_conversation uuid, in_profile uuid,
            in_message uuid, in_tone text)
        RETURNS boolean
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            SELECT in_module = 'social'
               AND in_tone IS NOT NULL
               AND andril_chat.operation_grant_matches(
                   ARRAY['append'], in_module, in_conversation, in_profile, in_message, in_tone)
               AND EXISTS (
                   SELECT 1 FROM andril_chat.social_mood_tone_vocabulary v
                   WHERE v.tone = in_tone AND v.enabled)
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.social_mood_tone_allowed(text,uuid,uuid,uuid,text) FROM PUBLIC;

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
            IF in_text IS NULL OR length(btrim(in_text)) = 0
                OR (in_mood_tone IS NOT NULL AND NOT andril_chat.social_mood_tone_allowed(
                    in_module, in_conversation_id, in_sender_profile, in_message_id, in_mood_tone)) THEN
                RETURN false;
            END IF;
            IF andril_chat.participant_authorized(in_subject, in_module, in_sender_profile) IS NOT TRUE THEN
                RETURN false;
            END IF;
            IF NOT EXISTS (
                SELECT 1 FROM andril_chat.conversation_participants p
                WHERE p.module = in_module AND p.conversation_id = in_conversation_id
                  AND p.module_profile_id = in_sender_profile AND p.is_active
            ) THEN RETURN false; END IF;

            INSERT INTO andril_chat.messages(
                message_id, module, conversation_id, sender_module_profile_id, text, mood_tone, created_at_utc)
            VALUES (in_message_id, in_module, in_conversation_id, in_sender_profile,
                in_text, in_mood_tone, in_created_at_utc)
            ON CONFLICT (message_id) DO NOTHING;

            RETURN EXISTS (
                SELECT 1 FROM andril_chat.messages m
                WHERE m.message_id = in_message_id AND m.module = in_module
                  AND m.conversation_id = in_conversation_id
                  AND m.sender_module_profile_id = in_sender_profile
                  AND m.text = in_text AND m.mood_tone IS NOT DISTINCT FROM in_mood_tone
            );
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.append_message(uuid,uuid,text,uuid,uuid,text,text,timestamptz) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE OR REPLACE FUNCTION andril_chat.append_message(
            in_subject uuid, in_message_id uuid, in_module text,
            in_conversation_id uuid, in_sender_profile uuid,
            in_text text, in_mood_tone text, in_created_at_utc timestamp with time zone)
        RETURNS boolean
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        BEGIN
            IF in_mood_tone IS NOT NULL OR in_text IS NULL OR length(btrim(in_text)) = 0 THEN RETURN false; END IF;
            IF andril_chat.participant_authorized(in_subject, in_module, in_sender_profile) IS NOT TRUE THEN RETURN false; END IF;
            IF NOT EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                WHERE p.module = in_module AND p.conversation_id = in_conversation_id
                  AND p.module_profile_id = in_sender_profile AND p.is_active) THEN RETURN false; END IF;
            INSERT INTO andril_chat.messages(message_id,module,conversation_id,sender_module_profile_id,text,mood_tone,created_at_utc)
            VALUES(in_message_id,in_module,in_conversation_id,in_sender_profile,in_text,NULL,in_created_at_utc)
            ON CONFLICT(message_id) DO NOTHING;
            RETURN EXISTS (SELECT 1 FROM andril_chat.messages m WHERE m.message_id=in_message_id
                AND m.module=in_module AND m.conversation_id=in_conversation_id
                AND m.sender_module_profile_id=in_sender_profile AND m.text=in_text AND m.mood_tone IS NULL);
        END; $fn$;
        REVOKE ALL ON FUNCTION andril_chat.append_message(uuid,uuid,text,uuid,uuid,text,text,timestamptz) FROM PUBLIC;
        DROP FUNCTION andril_chat.social_mood_tone_allowed(text,uuid,uuid,uuid,text);
        DROP TABLE andril_chat.social_mood_tone_vocabulary;
        ALTER TABLE andril_chat.messages DROP CONSTRAINT ck_chat_message_mood_tone_social;
        ALTER TABLE andril_chat.messages ADD CONSTRAINT ck_chat_message_mood_tone_pending CHECK (mood_tone IS NULL);
        """);
}
