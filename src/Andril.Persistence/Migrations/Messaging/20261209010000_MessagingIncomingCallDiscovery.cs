using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Messaging;

[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261209010000_MessagingIncomingCallDiscovery")]
public sealed class MessagingIncomingCallDiscovery : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_chat");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE INDEX ix_chat_incoming_ringing
        ON andril_chat.call_sessions(module, callee_profile_id, created_at_utc, call_id)
        WHERE status = 'ringing';

        -- Existing list grants are module/actor/transaction-bound. This additional
        -- SELECT policy permits only discovery candidates, never writes or tokens.
        -- The runtime has function EXECUTE only, with no direct table privileges.
        CREATE POLICY chat_incoming_candidates_select ON andril_chat.call_sessions
        FOR SELECT TO CURRENT_USER USING (
            status = 'ringing'
            AND callee_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
            AND andril_chat.operation_grant_matches(ARRAY['list'], module, NULL,
                callee_profile_id)
            AND EXISTS (SELECT 1 FROM andril_chat.conversation_participants cp
                WHERE cp.module = call_sessions.module
                  AND cp.conversation_id = call_sessions.conversation_id
                  AND cp.module_profile_id = call_sessions.callee_profile_id AND cp.is_active)
            AND EXISTS (SELECT 1 FROM andril_chat.conversations c
                WHERE c.module = call_sessions.module
                  AND c.conversation_id = call_sessions.conversation_id
                  AND c.conversation_kind = 'direct' AND c.group_id IS NULL));

        CREATE FUNCTION andril_chat.list_incoming_call_candidates(
            in_subject uuid, in_module text, in_profile uuid,
            in_after_time timestamptz, in_after_id uuid, in_limit integer)
        RETURNS TABLE(call_id uuid, conversation_id uuid, caller_profile_id uuid,
            created_at_utc timestamptz)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        BEGIN
            IF in_limit IS NULL OR in_limit < 1 OR in_limit > 100
                OR (in_after_time IS NULL) <> (in_after_id IS NULL)
                OR (in_after_time IS NOT NULL AND NOT isfinite(in_after_time))
                OR andril_chat.operation_grant_matches(ARRAY['list'], in_module, NULL, in_profile) IS NOT TRUE
                OR andril_chat.participant_authorized(in_subject, in_module, in_profile) IS NOT TRUE
            THEN RETURN; END IF;
            RETURN QUERY SELECT cs.call_id, cs.conversation_id, cs.caller_profile_id, cs.created_at_utc
            FROM andril_chat.call_sessions cs
            WHERE cs.module = in_module AND cs.callee_profile_id = in_profile
              AND cs.status = 'ringing'
              AND (in_after_time IS NULL OR (cs.created_at_utc, cs.call_id) > (in_after_time, in_after_id))
            ORDER BY cs.created_at_utc, cs.call_id LIMIT in_limit;
        END; $fn$;
        REVOKE ALL ON FUNCTION andril_chat.list_incoming_call_candidates(uuid,text,uuid,timestamptz,uuid,integer) FROM PUBLIC;

        CREATE FUNCTION andril_chat.read_incoming_call(
            in_subject uuid, in_module text, in_profile uuid, in_call uuid)
        RETURNS TABLE(call_id uuid, conversation_id uuid, call_type varchar,
            status varchar, version bigint, updated_at_utc timestamptz)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        BEGIN
            IF andril_chat.participant_authorized(in_subject, in_module, in_profile) IS NOT TRUE
            THEN RETURN; END IF;
            RETURN QUERY SELECT cs.call_id, cs.conversation_id, cs.call_type,
                cs.status, cs.version, cs.updated_at_utc
            FROM andril_chat.call_sessions cs
            WHERE cs.call_id = in_call AND cs.module = in_module
              AND cs.callee_profile_id = in_profile AND cs.status = 'ringing'
              AND andril_chat.operation_grant_matches(ARRAY['read_call'], cs.module,
                  cs.conversation_id, in_profile, cs.call_id, 'incoming', cs.caller_profile_id::text)
              AND EXISTS (SELECT 1 FROM andril_chat.conversations c
                  WHERE c.module = cs.module AND c.conversation_id = cs.conversation_id
                    AND c.conversation_kind = 'direct' AND c.group_id IS NULL);
        END; $fn$;
        REVOKE ALL ON FUNCTION andril_chat.read_incoming_call(uuid,text,uuid,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION andril_chat.read_incoming_call(uuid,text,uuid,uuid);
        DROP FUNCTION andril_chat.list_incoming_call_candidates(uuid,text,uuid,timestamptz,uuid,integer);
        DROP POLICY chat_incoming_candidates_select ON andril_chat.call_sessions;
        DROP INDEX andril_chat.ix_chat_incoming_ringing;
        """);
}
