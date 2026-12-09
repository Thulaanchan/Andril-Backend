using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Messaging;

[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261203040000_MessagingOperationGrants")]
public sealed class MessagingOperationGrants : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_chat");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE andril_chat.operation_grants (
            token uuid PRIMARY KEY,
            operation text NOT NULL CHECK (operation IN (
                'list', 'create_direct', 'sync_group', 'append', 'read',
                'receipt', 'read_receipts', 'create_call', 'read_call',
                'transition_call', 'webhook')),
            subject_id uuid NULL,
            account_id uuid NULL,
            module text NULL CHECK (module IS NULL OR module IN ('learning', 'hobbies', 'social')),
            actor_profile_id uuid NULL,
            conversation_id uuid NULL,
            resource_id uuid NULL,
            resource_text text NULL,
            resource_aux text NULL,
            group_id uuid NULL,
            backend_pid integer NOT NULL,
            transaction_id bigint NOT NULL,
            expires_at timestamptz NOT NULL,
            issued_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CHECK ((subject_id IS NOT NULL AND account_id IS NOT NULL)
                OR (operation = 'webhook' AND subject_id IS NULL AND account_id IS NULL))
        );
        CREATE INDEX ix_chat_operation_grants_expiry ON andril_chat.operation_grants(expires_at);
        REVOKE ALL ON andril_chat.operation_grants FROM PUBLIC;

        -- EXECUTE is granted only to the separately provisioned issuer role.
        -- The shared Accounts and Messaging execution roles cannot mint grants.
        CREATE FUNCTION andril_chat.issue_operation_grant(
            in_operation text, in_subject uuid, in_account uuid, in_module text, in_profile uuid,
            in_conversation uuid, in_resource uuid, in_resource_text text,
            in_resource_aux text, in_group uuid, in_backend_pid integer,
            in_transaction_id bigint)
        RETURNS uuid LANGUAGE plpgsql VOLATILE SECURITY DEFINER
        SET search_path = pg_catalog AS $fn$
        DECLARE issued uuid;
        BEGIN
            IF in_backend_pid IS NULL OR in_backend_pid < 1
               OR in_transaction_id IS NULL OR in_transaction_id < 1
               OR in_operation NOT IN ('list','create_direct','sync_group','append','read',
                   'receipt','read_receipts','create_call','read_call','transition_call','webhook')
               OR (in_operation <> 'webhook' AND
                   (in_subject IS NULL OR in_account IS NULL
                    OR in_module NOT IN ('learning','hobbies','social')
                    OR in_profile IS NULL))
               OR (in_operation = 'webhook' AND
                   (in_subject IS NOT NULL OR in_account IS NOT NULL
                    OR in_resource_text IS NULL OR in_resource_aux IS NULL))
            THEN
                RETURN NULL;
            END IF;

            -- Expired capabilities are never accepted; opportunistic cleanup
            -- bounds the table without granting DELETE to a runtime login.
            DELETE FROM andril_chat.operation_grants
             WHERE expires_at < clock_timestamp() - interval '1 minute';
            issued := gen_random_uuid();
            INSERT INTO andril_chat.operation_grants (
                token, operation, subject_id, account_id, module, actor_profile_id,
                conversation_id, resource_id, resource_text, resource_aux,
                group_id, backend_pid, transaction_id, expires_at)
            VALUES (issued, in_operation, in_subject, in_account, in_module, in_profile,
                in_conversation, in_resource, in_resource_text, in_resource_aux,
                in_group, in_backend_pid, in_transaction_id,
                clock_timestamp() + interval '15 seconds');
            RETURN issued;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.issue_operation_grant(
            text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint) FROM PUBLIC;

        -- Some existing Messaging-only deployment fixtures omit Groups. Delay
        -- the dependency until a group operation, and deny if it is absent.
        CREATE FUNCTION andril_chat.group_membership_current(in_group uuid, in_module text)
        RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER
        SET search_path = pg_catalog AS $fn$
        DECLARE allowed boolean;
        BEGIN
            EXECUTE $sql$
                SELECT EXISTS (
                    SELECT 1 FROM andril_groups.groups gr
                    JOIN andril_groups.memberships gm
                      ON gm.group_id = gr.id AND gm.module = gr.module
                    WHERE gr.id = $1 AND gr.module = $2
                      AND gr.is_active AND gm.departed_at_utc IS NULL
                      AND gm.profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                )
            $sql$ INTO allowed USING in_group, in_module;
            RETURN COALESCE(allowed, false);
        EXCEPTION WHEN undefined_table OR invalid_schema_name THEN
            RETURN false;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.group_membership_current(uuid,text) FROM PUBLIC;

        -- GUC values are only selectors. A matching unexpired grant, issued by a
        -- different database login, is the actual authority. Binding both PID
        -- and transaction ID prevents reuse after a pooled connection returns.
        CREATE FUNCTION andril_chat.operation_grant_matches(
            in_operations text[], in_module text, in_conversation uuid,
            in_profile uuid DEFAULT NULL, in_resource uuid DEFAULT NULL,
            in_resource_text text DEFAULT NULL, in_resource_aux text DEFAULT NULL)
        RETURNS boolean LANGUAGE sql VOLATILE SECURITY DEFINER
        SET search_path = pg_catalog AS $fn$
            SELECT EXISTS (
                SELECT 1 FROM andril_chat.operation_grants g
                WHERE g.token::text = current_setting('andril.chat_grant', true)
                  AND g.backend_pid = pg_backend_pid()
                  AND g.transaction_id = txid_current()
                  AND g.expires_at > clock_timestamp()
                  AND g.operation = ANY(in_operations)
                  AND g.module IS NOT DISTINCT FROM in_module
                  AND (g.module IS NULL OR
                       g.module = current_setting('andril.module', true))
                  AND (g.actor_profile_id IS NULL OR
                       g.actor_profile_id::text = current_setting('andril.profile', true))
                  AND (in_conversation IS NULL
                       OR g.conversation_id IS NOT DISTINCT FROM in_conversation
                       OR (g.operation = 'list' AND g.conversation_id IS NULL)
                       OR (g.operation = 'read_call' AND g.conversation_id IS NULL))
                  AND (in_profile IS NULL OR g.actor_profile_id = in_profile
                       OR (g.operation = 'create_direct' AND g.resource_id = in_profile))
                  AND (in_resource IS NULL OR g.resource_id = in_resource)
                  AND (in_resource_text IS NULL OR g.resource_text = in_resource_text)
                  AND (in_resource_aux IS NULL OR g.resource_aux = in_resource_aux)
                  AND (g.subject_id IS NULL OR
                       g.subject_id::text = current_setting('andril.subject', true))
                  AND (g.account_id IS NULL OR
                       g.account_id::text = current_setting('andril.account', true))
                  AND (g.group_id IS NULL OR
                       andril_chat.group_membership_current(g.group_id, g.module))
            );
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.operation_grant_matches(
            text[],text,uuid,uuid,uuid,text,text) FROM PUBLIC;

        -- The published Identity lifecycle is FORCE RLS. Its Messaging lookup
        -- needs a narrowly scoped read for the verified actor and, while
        -- creating a direct conversation, the peer bound to the grant.
        DO $policy$ BEGIN
          IF to_regclass('andril_identity.account_module_lifecycles') IS NOT NULL
             AND to_regclass('andril_identity.private_module_profiles') IS NOT NULL THEN
            EXECUTE $sql$ CREATE POLICY chat_lifecycle_grant_read
            ON andril_identity.account_module_lifecycles
            FOR SELECT TO CURRENT_USER USING (
                account_module_lifecycles.module = nullif(current_setting('andril.module',true),'')
                AND (account_module_lifecycles.account_id =
                        nullif(current_setting('andril.account',true),'')::uuid
                     AND andril_chat.operation_grant_matches(
                         ARRAY['list','create_direct','sync_group','append','read',
                               'receipt','read_receipts','create_call','read_call','transition_call'],
                         account_module_lifecycles.module, NULL,
                         nullif(current_setting('andril.profile',true),'')::uuid)
                     OR EXISTS (
                         SELECT 1 FROM andril_identity.private_module_profiles peer
                         WHERE peer.account_id = account_module_lifecycles.account_id
                           AND peer.module = account_module_lifecycles.module
                           AND andril_chat.operation_grant_matches(
                               ARRAY['create_direct'], peer.module, NULL, peer.id)))
            ) $sql$;
          END IF;
          IF to_regclass('andril_identity.account_owner_states') IS NOT NULL
             AND to_regclass('andril_identity.private_module_profiles') IS NOT NULL THEN
            EXECUTE $sql$ CREATE POLICY chat_owner_state_grant_read
            ON andril_identity.account_owner_states
            FOR SELECT TO CURRENT_USER USING (
                account_owner_states.account_id =
                    nullif(current_setting('andril.account',true),'')::uuid
                AND andril_chat.operation_grant_matches(
                    ARRAY['list','create_direct','sync_group','append','read',
                          'receipt','read_receipts','create_call','read_call','transition_call'],
                    nullif(current_setting('andril.module',true),''), NULL,
                    nullif(current_setting('andril.profile',true),'')::uuid)
                OR EXISTS (
                    SELECT 1 FROM andril_identity.private_module_profiles peer
                    WHERE peer.account_id = account_owner_states.account_id
                      AND peer.module = nullif(current_setting('andril.module',true),'')
                      AND andril_chat.operation_grant_matches(
                          ARRAY['create_direct'], peer.module, NULL, peer.id))
            ) $sql$;
          END IF;
        END $policy$;

        DROP POLICY chat_conversations_participant_select ON andril_chat.conversations;
        DROP POLICY chat_participants_member_select ON andril_chat.conversation_participants;
        DROP POLICY chat_messages_participant_select ON andril_chat.messages;
        DROP POLICY chat_message_receipts_scope ON andril_chat.message_receipts;
        DROP POLICY chat_call_sessions_owner ON andril_chat.call_sessions;
        DROP POLICY chat_call_webhooks_owner ON andril_chat.call_webhook_events;

        CREATE POLICY chat_participants_member_select ON andril_chat.conversation_participants
            FOR SELECT TO CURRENT_USER USING (
                conversation_participants.is_active
                AND conversation_participants.module = nullif(current_setting('andril.module',true),'')
                AND andril_chat.operation_grant_matches(
                    ARRAY['list','create_direct','sync_group','append','read','receipt',
                          'read_receipts','create_call','read_call','transition_call'],
                    conversation_participants.module, conversation_participants.conversation_id)
                AND (conversation_participants.module_profile_id =
                     nullif(current_setting('andril.profile',true),'')::uuid
                     OR andril_chat.operation_grant_matches(
                         ARRAY['create_direct','sync_group','create_call'],
                         conversation_participants.module, conversation_participants.conversation_id))
            );
        CREATE POLICY chat_conversations_participant_select ON andril_chat.conversations
            FOR SELECT TO CURRENT_USER USING (
                conversations.module = nullif(current_setting('andril.module',true),'')
                AND andril_chat.operation_grant_matches(
                    ARRAY['list','create_direct','sync_group','append','read','receipt',
                          'read_receipts','create_call','read_call','transition_call'],
                    conversations.module, conversations.conversation_id)
                AND (conversations.group_id IS NULL OR
                     andril_chat.group_membership_current(conversations.group_id, conversations.module))
                AND (andril_chat.operation_grant_matches(
                    ARRAY['sync_group'], conversations.module,
                    conversations.conversation_id, NULL, conversations.group_id)
                OR EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants cp
                    WHERE cp.module = conversations.module
                      AND cp.conversation_id = conversations.conversation_id
                      AND cp.module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                      AND cp.is_active))
            );
        CREATE POLICY chat_messages_participant_select ON andril_chat.messages
            FOR SELECT TO CURRENT_USER USING (
                messages.module = nullif(current_setting('andril.module',true),'')
                AND andril_chat.operation_grant_matches(
                    ARRAY['list','append','read','receipt','read_receipts'],
                    messages.module, messages.conversation_id)
                AND EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants cp
                    WHERE cp.module = messages.module
                      AND cp.conversation_id = messages.conversation_id
                      AND cp.module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                      AND cp.is_active)
                AND EXISTS (
                    SELECT 1 FROM andril_chat.conversations c
                    WHERE c.module = messages.module
                      AND c.conversation_id = messages.conversation_id)
            );
        CREATE POLICY chat_message_receipts_scope ON andril_chat.message_receipts
            FOR SELECT TO CURRENT_USER USING (
                andril_chat.operation_grant_matches(
                    ARRAY['list','receipt','read_receipts'],
                    message_receipts.module, message_receipts.conversation_id)
                AND EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants cp
                    WHERE cp.module = message_receipts.module
                      AND cp.conversation_id = message_receipts.conversation_id
                      AND cp.module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                      AND cp.is_active)
                AND EXISTS (
                    SELECT 1 FROM andril_chat.conversations c
                    WHERE c.module = message_receipts.module
                      AND c.conversation_id = message_receipts.conversation_id)
            );
        CREATE POLICY chat_call_sessions_select ON andril_chat.call_sessions
            FOR SELECT TO CURRENT_USER USING (
                andril_chat.operation_grant_matches(
                    ARRAY['create_call','read_call','transition_call'],
                    call_sessions.module, call_sessions.conversation_id,
                    NULL, call_sessions.call_id)
                AND nullif(current_setting('andril.profile',true),'')::uuid
                    IN (call_sessions.caller_profile_id, call_sessions.callee_profile_id)
                AND EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants cp
                    WHERE cp.module = call_sessions.module
                      AND cp.conversation_id = call_sessions.conversation_id
                      AND cp.module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                      AND cp.is_active)
                AND EXISTS (
                    SELECT 1 FROM andril_chat.conversations c
                    WHERE c.module = call_sessions.module
                      AND c.conversation_id = call_sessions.conversation_id)
            );

        CREATE POLICY chat_conversations_create ON andril_chat.conversations
            FOR INSERT TO CURRENT_USER WITH CHECK (
                andril_chat.operation_grant_matches(
                    ARRAY['create_direct','sync_group'], module, conversation_id,
                    NULL, group_id)
            );
        CREATE POLICY chat_participants_create ON andril_chat.conversation_participants
            FOR INSERT TO CURRENT_USER WITH CHECK (
                andril_chat.operation_grant_matches(
                    ARRAY['create_direct','sync_group'], module, conversation_id,
                    CASE WHEN andril_chat.operation_grant_matches(
                        ARRAY['create_direct'], module, conversation_id)
                    THEN module_profile_id ELSE NULL END)
            );
        CREATE POLICY chat_participants_sync ON andril_chat.conversation_participants
            FOR UPDATE TO CURRENT_USER
            USING (andril_chat.operation_grant_matches(
                ARRAY['sync_group'], module, conversation_id))
            WITH CHECK (andril_chat.operation_grant_matches(
                ARRAY['sync_group'], module, conversation_id));
        CREATE POLICY chat_messages_append ON andril_chat.messages
            FOR INSERT TO CURRENT_USER WITH CHECK (
                sender_module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                AND EXISTS (SELECT 1 FROM andril_chat.conversations c
                    WHERE c.module = messages.module
                      AND c.conversation_id = messages.conversation_id)
                AND andril_chat.operation_grant_matches(
                    ARRAY['append'], module, conversation_id,
                    sender_module_profile_id, message_id)
            );
        CREATE POLICY chat_receipts_create ON andril_chat.message_receipts
            FOR INSERT TO CURRENT_USER WITH CHECK (
                reader_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                AND EXISTS (SELECT 1 FROM andril_chat.conversations c
                    WHERE c.module = message_receipts.module
                      AND c.conversation_id = message_receipts.conversation_id)
                AND andril_chat.operation_grant_matches(
                    ARRAY['receipt'], module, conversation_id,
                    reader_profile_id, message_id)
            );
        CREATE POLICY chat_calls_create ON andril_chat.call_sessions
            FOR INSERT TO CURRENT_USER WITH CHECK (
                caller_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                AND EXISTS (SELECT 1 FROM andril_chat.conversations c
                    WHERE c.module = call_sessions.module
                      AND c.conversation_id = call_sessions.conversation_id)
                AND andril_chat.operation_grant_matches(
                    ARRAY['create_call'], module, conversation_id,
                    caller_profile_id, call_id)
            );
        CREATE POLICY chat_calls_transition ON andril_chat.call_sessions
            FOR UPDATE TO CURRENT_USER
            USING (andril_chat.operation_grant_matches(
                ARRAY['transition_call'], module, conversation_id,
                NULL, call_id)
                AND EXISTS (SELECT 1 FROM andril_chat.conversations c
                    WHERE c.module = call_sessions.module
                      AND c.conversation_id = call_sessions.conversation_id)
                AND nullif(current_setting('andril.profile',true),'')::uuid
                    IN (caller_profile_id, callee_profile_id))
            WITH CHECK (andril_chat.operation_grant_matches(
                ARRAY['transition_call'], module, conversation_id,
                NULL, call_id, status)
                AND (CASE
                    WHEN status IN ('accepted','rejected') THEN
                        callee_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                    WHEN status = 'cancelled' THEN
                        caller_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                    ELSE nullif(current_setting('andril.profile',true),'')::uuid
                        IN (caller_profile_id, callee_profile_id)
                END));
        CREATE POLICY chat_webhooks_create ON andril_chat.call_webhook_events
            FOR INSERT TO CURRENT_USER WITH CHECK (
                andril_chat.operation_grant_matches(
                    ARRAY['webhook'], NULL, NULL, NULL, NULL,
                    provider_event_id,
                    room_name || E'\n' || event_kind || E'\n' || fingerprint)
            );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        -- Rollback restores the previous restricted SELECT rules. No write
        -- policies are restored, so a rollback cannot broaden function access.
        DO $policy$ BEGIN
          IF to_regclass('andril_identity.account_owner_states') IS NOT NULL THEN
            EXECUTE 'DROP POLICY IF EXISTS chat_owner_state_grant_read ON andril_identity.account_owner_states';
          END IF;
          IF to_regclass('andril_identity.account_module_lifecycles') IS NOT NULL THEN
            EXECUTE 'DROP POLICY IF EXISTS chat_lifecycle_grant_read ON andril_identity.account_module_lifecycles';
          END IF;
        END $policy$;
        DROP POLICY chat_webhooks_create ON andril_chat.call_webhook_events;
        DROP POLICY chat_calls_transition ON andril_chat.call_sessions;
        DROP POLICY chat_calls_create ON andril_chat.call_sessions;
        DROP POLICY chat_receipts_create ON andril_chat.message_receipts;
        DROP POLICY chat_messages_append ON andril_chat.messages;
        DROP POLICY chat_participants_sync ON andril_chat.conversation_participants;
        DROP POLICY chat_participants_create ON andril_chat.conversation_participants;
        DROP POLICY chat_conversations_create ON andril_chat.conversations;
        DROP POLICY chat_call_sessions_select ON andril_chat.call_sessions;
        DROP POLICY chat_message_receipts_scope ON andril_chat.message_receipts;
        DROP POLICY chat_messages_participant_select ON andril_chat.messages;
        DROP POLICY chat_conversations_participant_select ON andril_chat.conversations;
        DROP POLICY chat_participants_member_select ON andril_chat.conversation_participants;

        CREATE POLICY chat_participants_member_select ON andril_chat.conversation_participants
            FOR SELECT TO CURRENT_USER USING (
                module = nullif(current_setting('andril.module',true),'')
                AND module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                AND is_active);
        CREATE POLICY chat_conversations_participant_select ON andril_chat.conversations
            FOR SELECT TO CURRENT_USER USING (
                conversations.module = nullif(current_setting('andril.module',true),'')
                AND EXISTS (SELECT 1 FROM andril_chat.conversation_participants cp
                    WHERE cp.module = conversations.module
                      AND cp.conversation_id = conversations.conversation_id
                      AND cp.module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                      AND cp.is_active));
        CREATE POLICY chat_messages_participant_select ON andril_chat.messages
            FOR SELECT TO CURRENT_USER USING (
                messages.module = nullif(current_setting('andril.module',true),'')
                AND EXISTS (SELECT 1 FROM andril_chat.conversation_participants cp
                    WHERE cp.module = messages.module
                      AND cp.conversation_id = messages.conversation_id
                      AND cp.module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                      AND cp.is_active));
        CREATE POLICY chat_message_receipts_scope ON andril_chat.message_receipts
            FOR SELECT TO CURRENT_USER USING (
                message_receipts.module = nullif(current_setting('andril.module',true),'')
                AND EXISTS (SELECT 1 FROM andril_chat.conversation_participants cp
                    WHERE cp.module = message_receipts.module
                      AND cp.conversation_id = message_receipts.conversation_id
                      AND cp.module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                      AND cp.is_active));
        CREATE POLICY chat_call_sessions_owner ON andril_chat.call_sessions
            TO CURRENT_USER USING (false) WITH CHECK (false);
        CREATE POLICY chat_call_webhooks_owner ON andril_chat.call_webhook_events
            TO CURRENT_USER USING (false) WITH CHECK (false);

        DROP FUNCTION andril_chat.group_membership_current(uuid,text);
        DROP FUNCTION andril_chat.operation_grant_matches(text[],text,uuid,uuid,uuid,text,text);
        DROP FUNCTION andril_chat.issue_operation_grant(text,uuid,uuid,text,uuid,uuid,uuid,text,text,uuid,integer,bigint);
        DROP TABLE andril_chat.operation_grants;
        """);
}
