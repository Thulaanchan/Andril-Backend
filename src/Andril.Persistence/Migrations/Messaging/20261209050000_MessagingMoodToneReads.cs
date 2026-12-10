using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Messaging;

[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261209050000_MessagingMoodToneReads")]
public sealed class MessagingMoodToneReads : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION andril_chat.read_message(uuid,text,uuid,uuid,uuid);
        DROP FUNCTION andril_chat.read_messages(uuid,text,uuid,uuid,integer);
        DROP FUNCTION andril_chat.read_messages_before(uuid,varchar,uuid,uuid,timestamptz,integer);

        CREATE FUNCTION andril_chat.read_message(
            in_subject uuid, in_module text, in_conversation_id uuid,
            in_actor_profile uuid, in_message_id uuid)
        RETURNS TABLE(message_id uuid, sender_module_profile_id uuid, text text,
            mood_tone text, created_at_utc timestamptz)
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            SELECT m.message_id, m.sender_module_profile_id, m.text, m.mood_tone, m.created_at_utc
            FROM andril_chat.messages m
            WHERE m.message_id = in_message_id AND m.module = in_module
              AND m.conversation_id = in_conversation_id
              AND andril_chat.participant_authorized(in_subject, in_module, in_actor_profile) IS TRUE
              AND EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                  WHERE p.module = in_module AND p.conversation_id = in_conversation_id
                    AND p.module_profile_id = in_actor_profile AND p.is_active);
        $fn$;

        CREATE FUNCTION andril_chat.read_messages(
            in_subject uuid, in_module text, in_conversation_id uuid,
            in_actor_profile uuid, in_limit integer)
        RETURNS TABLE(message_id uuid, sender_module_profile_id uuid, text text,
            mood_tone text, created_at_utc timestamptz)
        LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        BEGIN
            IF in_limit < 1 OR in_limit > 100
               OR andril_chat.participant_authorized(in_subject, in_module, in_actor_profile) IS NOT TRUE
               OR NOT EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                   WHERE p.module = in_module AND p.conversation_id = in_conversation_id
                     AND p.module_profile_id = in_actor_profile AND p.is_active) THEN
                RETURN;
            END IF;
            RETURN QUERY SELECT m.message_id, m.sender_module_profile_id, m.text, m.mood_tone, m.created_at_utc
                FROM andril_chat.messages m
                WHERE m.module = in_module AND m.conversation_id = in_conversation_id
                ORDER BY m.created_at_utc DESC, m.message_id DESC LIMIT in_limit;
        END;
        $fn$;

        CREATE FUNCTION andril_chat.read_messages_before(
            in_subject_id uuid, in_module varchar, in_conversation_id uuid,
            in_actor_profile uuid, in_before_utc timestamptz, in_limit integer)
        RETURNS TABLE(message_id uuid, sender_module_profile_id uuid, text text,
            mood_tone text, created_at_utc timestamptz)
        LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE bounded integer;
        BEGIN
            IF in_subject_id IS NULL OR in_conversation_id IS NULL OR in_actor_profile IS NULL
               OR in_module NOT IN ('learning','hobbies','social')
               OR andril_chat.participant_authorized(in_subject_id, in_module, in_actor_profile) IS NOT TRUE
               OR NOT EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                   WHERE p.module = in_module AND p.conversation_id = in_conversation_id
                     AND p.module_profile_id = in_actor_profile AND p.is_active) THEN
                RETURN;
            END IF;
            bounded := LEAST(GREATEST(COALESCE(in_limit, 50), 1), 100);
            RETURN QUERY SELECT m.message_id, m.sender_module_profile_id, m.text, m.mood_tone, m.created_at_utc
                FROM andril_chat.messages m
                WHERE m.module = in_module AND m.conversation_id = in_conversation_id
                  AND (in_before_utc IS NULL OR m.created_at_utc < in_before_utc)
                ORDER BY m.created_at_utc DESC, m.message_id DESC LIMIT bounded;
        END;
        $fn$;

        REVOKE ALL ON FUNCTION andril_chat.read_message(uuid,text,uuid,uuid,uuid) FROM PUBLIC;
        REVOKE ALL ON FUNCTION andril_chat.read_messages(uuid,text,uuid,uuid,integer) FROM PUBLIC;
        REVOKE ALL ON FUNCTION andril_chat.read_messages_before(uuid,varchar,uuid,uuid,timestamptz,integer) FROM PUBLIC;
        DO $grant$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'andril_chat_runtime') THEN
                EXECUTE 'GRANT EXECUTE ON FUNCTION andril_chat.read_message(uuid,text,uuid,uuid,uuid) TO andril_chat_runtime';
                EXECUTE 'GRANT EXECUTE ON FUNCTION andril_chat.read_messages(uuid,text,uuid,uuid,integer) TO andril_chat_runtime';
                EXECUTE 'GRANT EXECUTE ON FUNCTION andril_chat.read_messages_before(uuid,varchar,uuid,uuid,timestamptz,integer) TO andril_chat_runtime';
            END IF;
        END $grant$;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION andril_chat.read_message(uuid,text,uuid,uuid,uuid);
        DROP FUNCTION andril_chat.read_messages(uuid,text,uuid,uuid,integer);
        DROP FUNCTION andril_chat.read_messages_before(uuid,varchar,uuid,uuid,timestamptz,integer);

        CREATE FUNCTION andril_chat.read_message(
            in_subject uuid, in_module text, in_conversation_id uuid,
            in_actor_profile uuid, in_message_id uuid)
        RETURNS TABLE(message_id uuid, sender_module_profile_id uuid, text text, created_at_utc timestamptz)
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            SELECT m.message_id, m.sender_module_profile_id, m.text, m.created_at_utc
            FROM andril_chat.messages m
            WHERE m.message_id = in_message_id AND m.module = in_module
              AND m.conversation_id = in_conversation_id
              AND andril_chat.participant_authorized(in_subject, in_module, in_actor_profile) IS TRUE
              AND EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                  WHERE p.module = in_module AND p.conversation_id = in_conversation_id
                    AND p.module_profile_id = in_actor_profile AND p.is_active);
        $fn$;

        CREATE FUNCTION andril_chat.read_messages(
            in_subject uuid, in_module text, in_conversation_id uuid,
            in_actor_profile uuid, in_limit integer)
        RETURNS TABLE(message_id uuid, sender_module_profile_id uuid, text text, created_at_utc timestamptz)
        LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        BEGIN
            IF in_limit < 1 OR in_limit > 100
               OR andril_chat.participant_authorized(in_subject, in_module, in_actor_profile) IS NOT TRUE
               OR NOT EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                   WHERE p.module = in_module AND p.conversation_id = in_conversation_id
                     AND p.module_profile_id = in_actor_profile AND p.is_active) THEN RETURN; END IF;
            RETURN QUERY SELECT m.message_id, m.sender_module_profile_id, m.text, m.created_at_utc
                FROM andril_chat.messages m WHERE m.module = in_module AND m.conversation_id = in_conversation_id
                ORDER BY m.created_at_utc DESC, m.message_id DESC LIMIT in_limit;
        END;
        $fn$;

        CREATE FUNCTION andril_chat.read_messages_before(
            in_subject_id uuid, in_module varchar, in_conversation_id uuid,
            in_actor_profile uuid, in_before_utc timestamptz, in_limit integer)
        RETURNS TABLE(message_id uuid, sender_module_profile_id uuid, text text, created_at_utc timestamptz)
        LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE bounded integer;
        BEGIN
            IF in_subject_id IS NULL OR in_conversation_id IS NULL OR in_actor_profile IS NULL
               OR in_module NOT IN ('learning','hobbies','social')
               OR andril_chat.participant_authorized(in_subject_id, in_module, in_actor_profile) IS NOT TRUE
               OR NOT EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                   WHERE p.module = in_module AND p.conversation_id = in_conversation_id
                     AND p.module_profile_id = in_actor_profile AND p.is_active) THEN RETURN; END IF;
            bounded := LEAST(GREATEST(COALESCE(in_limit, 50), 1), 100);
            RETURN QUERY SELECT m.message_id, m.sender_module_profile_id, m.text, m.created_at_utc
                FROM andril_chat.messages m WHERE m.module = in_module AND m.conversation_id = in_conversation_id
                  AND (in_before_utc IS NULL OR m.created_at_utc < in_before_utc)
                ORDER BY m.created_at_utc DESC, m.message_id DESC LIMIT bounded;
        END;
        $fn$;

        REVOKE ALL ON FUNCTION andril_chat.read_message(uuid,text,uuid,uuid,uuid) FROM PUBLIC;
        REVOKE ALL ON FUNCTION andril_chat.read_messages(uuid,text,uuid,uuid,integer) FROM PUBLIC;
        REVOKE ALL ON FUNCTION andril_chat.read_messages_before(uuid,varchar,uuid,uuid,timestamptz,integer) FROM PUBLIC;
        DO $grant$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'andril_chat_runtime') THEN
                EXECUTE 'GRANT EXECUTE ON FUNCTION andril_chat.read_message(uuid,text,uuid,uuid,uuid) TO andril_chat_runtime';
                EXECUTE 'GRANT EXECUTE ON FUNCTION andril_chat.read_messages(uuid,text,uuid,uuid,integer) TO andril_chat_runtime';
                EXECUTE 'GRANT EXECUTE ON FUNCTION andril_chat.read_messages_before(uuid,varchar,uuid,uuid,timestamptz,integer) TO andril_chat_runtime';
            END IF;
        END $grant$;
        """);
}
