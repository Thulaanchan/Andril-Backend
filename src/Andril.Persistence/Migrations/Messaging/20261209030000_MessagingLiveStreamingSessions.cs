using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Messaging;

[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261209030000_MessagingLiveStreamingSessions")]
public sealed class MessagingLiveStreamingSessions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE andril_chat.operation_grants
            DROP CONSTRAINT operation_grants_operation_check;
        ALTER TABLE andril_chat.operation_grants ADD CONSTRAINT operation_grants_operation_check
            CHECK (operation IN ('list','create_direct','sync_group','append','read',
                'receipt','read_receipts','create_call','read_call','transition_call','webhook',
                'create_stream','read_stream','join_stream','leave_stream','transition_stream'));
        CREATE OR REPLACE FUNCTION andril_chat.issue_operation_grant(
            in_operation text, in_subject uuid, in_account uuid, in_module text, in_profile uuid,
            in_conversation uuid, in_resource uuid, in_resource_text text,
            in_resource_aux text, in_group uuid, in_backend_pid integer, in_transaction_id bigint)
        RETURNS uuid LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE issued uuid;
        BEGIN
            IF in_backend_pid IS NULL OR in_backend_pid < 1 OR in_transaction_id IS NULL OR in_transaction_id < 1
               OR in_operation NOT IN ('list','create_direct','sync_group','append','read','receipt',
                   'read_receipts','create_call','read_call','transition_call','webhook',
                   'create_stream','read_stream','join_stream','leave_stream','transition_stream')
               OR (in_operation <> 'webhook' AND (in_subject IS NULL OR in_account IS NULL
                   OR in_module NOT IN ('learning','hobbies','social') OR in_profile IS NULL))
               OR (in_operation = 'webhook' AND (in_subject IS NOT NULL OR in_account IS NOT NULL
                   OR in_resource_text IS NULL OR in_resource_aux IS NULL)) THEN RETURN NULL; END IF;
            DELETE FROM andril_chat.operation_grants
             WHERE expires_at < clock_timestamp() - interval '1 minute';
            issued := gen_random_uuid();
            INSERT INTO andril_chat.operation_grants(token,operation,subject_id,account_id,module,actor_profile_id,
                conversation_id,resource_id,resource_text,resource_aux,group_id,backend_pid,transaction_id,expires_at)
            VALUES(issued,in_operation,in_subject,in_account,in_module,in_profile,in_conversation,in_resource,
                in_resource_text,in_resource_aux,in_group,in_backend_pid,in_transaction_id,
                clock_timestamp()+interval '15 seconds');
            RETURN issued;
        END;
        $fn$;

        CREATE TABLE andril_chat.live_stream_sessions (
            stream_id uuid PRIMARY KEY CHECK (stream_id <> '00000000-0000-0000-0000-000000000000'::uuid),
            module character varying(16) COLLATE "C" NOT NULL
                CHECK (module IN ('learning', 'hobbies', 'social')),
            conversation_id uuid NOT NULL,
            host_profile_id uuid NOT NULL CHECK (host_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
            room_name character varying(128) COLLATE "C" NOT NULL UNIQUE CHECK (btrim(room_name) <> ''),
            participant_limit integer NOT NULL CHECK (participant_limit >= 2),
            state character varying(16) COLLATE "C" NOT NULL DEFAULT 'pending'
                CHECK (state IN ('pending', 'live', 'ended', 'revoked', 'expired', 'failed')),
            idempotency_key uuid NOT NULL CHECK (idempotency_key <> '00000000-0000-0000-0000-000000000000'::uuid),
            request_fingerprint character(64) COLLATE "C" NOT NULL CHECK (request_fingerprint ~ '^[0-9a-f]{64}$'),
            created_at_utc timestamptz NOT NULL CHECK (isfinite(created_at_utc)),
            expires_at_utc timestamptz NOT NULL CHECK (isfinite(expires_at_utc) AND expires_at_utc > created_at_utc),
            started_at_utc timestamptz NULL CHECK (started_at_utc IS NULL OR isfinite(started_at_utc)),
            ended_at_utc timestamptz NULL CHECK (ended_at_utc IS NULL OR isfinite(ended_at_utc)),
            version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
            CONSTRAINT uq_live_stream_idempotency UNIQUE (module, host_profile_id, idempotency_key),
            CONSTRAINT fk_live_stream_conversation FOREIGN KEY (module, conversation_id)
                REFERENCES andril_chat.conversations(module, conversation_id) ON DELETE RESTRICT,
            CONSTRAINT fk_live_stream_host FOREIGN KEY (module, conversation_id, host_profile_id)
                REFERENCES andril_chat.conversation_participants(module, conversation_id, module_profile_id) ON DELETE RESTRICT,
            CONSTRAINT ck_live_stream_lifecycle CHECK (
                (state = 'pending' AND started_at_utc IS NULL AND ended_at_utc IS NULL)
                OR (state = 'live' AND started_at_utc IS NOT NULL AND ended_at_utc IS NULL)
                OR (state IN ('ended', 'revoked', 'expired', 'failed') AND ended_at_utc IS NOT NULL))
        );
        CREATE UNIQUE INDEX uq_live_stream_active_conversation
            ON andril_chat.live_stream_sessions(module, conversation_id)
            WHERE state IN ('pending', 'live');
        CREATE INDEX ix_live_stream_expiry ON andril_chat.live_stream_sessions(expires_at_utc)
            WHERE state IN ('pending', 'live');

        CREATE TABLE andril_chat.live_stream_participants (
            stream_id uuid NOT NULL REFERENCES andril_chat.live_stream_sessions(stream_id) ON DELETE RESTRICT,
            profile_id uuid NOT NULL CHECK (profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
            role character varying(8) COLLATE "C" NOT NULL CHECK (role IN ('host', 'viewer')),
            joined_at_utc timestamptz NOT NULL CHECK (isfinite(joined_at_utc)),
            left_at_utc timestamptz NULL CHECK (left_at_utc IS NULL OR isfinite(left_at_utc)),
            revoked_at_utc timestamptz NULL CHECK (revoked_at_utc IS NULL OR isfinite(revoked_at_utc)),
            version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
            PRIMARY KEY (stream_id, profile_id),
            CONSTRAINT ck_live_stream_participant_host CHECK (role <> 'host' OR left_at_utc IS NULL)
        );
        CREATE INDEX ix_live_stream_participant_active ON andril_chat.live_stream_participants(stream_id)
            WHERE left_at_utc IS NULL AND revoked_at_utc IS NULL;
        REVOKE ALL ON andril_chat.live_stream_sessions, andril_chat.live_stream_participants FROM PUBLIC;
        ALTER TABLE andril_chat.live_stream_sessions ENABLE ROW LEVEL SECURITY;
        ALTER TABLE andril_chat.live_stream_sessions FORCE ROW LEVEL SECURITY;
        CREATE POLICY live_stream_sessions_owner ON andril_chat.live_stream_sessions
            FOR ALL TO CURRENT_USER USING (true) WITH CHECK (true);
        ALTER TABLE andril_chat.live_stream_participants ENABLE ROW LEVEL SECURITY;
        ALTER TABLE andril_chat.live_stream_participants FORCE ROW LEVEL SECURITY;
        CREATE POLICY live_stream_participants_owner ON andril_chat.live_stream_participants
            FOR ALL TO CURRENT_USER USING (true) WITH CHECK (true);

        CREATE POLICY chat_stream_conversations_select ON andril_chat.conversations
            FOR SELECT TO CURRENT_USER USING (
                module = nullif(current_setting('andril.module',true),'')
                AND andril_chat.operation_grant_matches(
                    ARRAY['create_stream','read_stream','join_stream','leave_stream','transition_stream'],
                    module,conversation_id,nullif(current_setting('andril.profile',true),'')::uuid)
                AND EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module = conversations.module AND p.conversation_id = conversations.conversation_id
                      AND p.module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid AND p.is_active));
        CREATE POLICY chat_stream_participants_select ON andril_chat.conversation_participants
            FOR SELECT TO CURRENT_USER USING (
                module = nullif(current_setting('andril.module',true),'')
                AND module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                AND is_active
                AND andril_chat.operation_grant_matches(
                    ARRAY['create_stream','read_stream','join_stream','leave_stream','transition_stream'],
                    module,conversation_id,module_profile_id));

        DO $identity_policies$ BEGIN
            IF to_regclass('andril_identity.account_module_lifecycles') IS NOT NULL THEN
                EXECUTE $sql$ CREATE POLICY chat_stream_lifecycle_select
                    ON andril_identity.account_module_lifecycles FOR SELECT TO CURRENT_USER USING (
                        account_id = nullif(current_setting('andril.account',true),'')::uuid
                        AND module = nullif(current_setting('andril.module',true),'')
                        AND andril_chat.operation_grant_matches(
                            ARRAY['create_stream','read_stream','join_stream','leave_stream','transition_stream'],
                            module,NULL,nullif(current_setting('andril.profile',true),'')::uuid)) $sql$;
            END IF;
            IF to_regclass('andril_identity.account_owner_states') IS NOT NULL THEN
                EXECUTE $sql$ CREATE POLICY chat_stream_owner_state_select
                    ON andril_identity.account_owner_states FOR SELECT TO CURRENT_USER USING (
                        account_id = nullif(current_setting('andril.account',true),'')::uuid
                        AND andril_chat.operation_grant_matches(
                            ARRAY['create_stream','read_stream','join_stream','leave_stream','transition_stream'],
                            nullif(current_setting('andril.module',true),''),NULL,
                            nullif(current_setting('andril.profile',true),'')::uuid)) $sql$;
            END IF;
        END $identity_policies$;

        CREATE FUNCTION andril_chat.create_live_stream_session(
            in_stream_id uuid,in_subject uuid,in_module varchar,in_conversation uuid,in_profile uuid,
            in_room_name varchar,in_idempotency uuid,in_fingerprint text,in_limit integer,
            in_now timestamptz,in_expires timestamptz)
        RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE existing andril_chat.live_stream_sessions%ROWTYPE;
        BEGIN
            IF in_stream_id IS NULL OR in_subject IS NULL OR in_profile IS NULL OR in_conversation IS NULL
               OR in_idempotency IS NULL OR in_fingerprint !~ '^[0-9a-f]{64}$'
               OR in_module NOT IN ('learning','hobbies','social') OR in_limit < 2
               OR in_now IS NULL OR in_expires IS NULL OR NOT isfinite(in_now) OR NOT isfinite(in_expires)
               OR in_expires <= in_now OR in_room_name IS NULL OR in_room_name !~ '^andril-stream-[a-z]+-[0-9a-f]{32}$'
               OR andril_chat.operation_grant_matches(ARRAY['create_stream'],in_module,in_conversation,
                    in_profile,in_stream_id,in_idempotency::text,in_fingerprint) IS NOT TRUE
               OR andril_chat.participant_authorized(in_subject,in_module,in_profile) IS NOT TRUE
               OR NOT EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module=in_module AND p.conversation_id=in_conversation
                      AND p.module_profile_id=in_profile AND p.is_active) THEN RETURN NULL; END IF;

            PERFORM pg_advisory_xact_lock(hashtextextended(in_module||':'||in_profile::text||':'||in_idempotency::text,0));
            SELECT * INTO existing FROM andril_chat.live_stream_sessions s
                WHERE s.module=in_module AND s.host_profile_id=in_profile AND s.idempotency_key=in_idempotency;
            IF FOUND THEN
                IF existing.request_fingerprint=in_fingerprint AND existing.conversation_id=in_conversation
                   AND existing.participant_limit=in_limit THEN RETURN existing.stream_id; END IF;
                RETURN NULL;
            END IF;

            INSERT INTO andril_chat.live_stream_sessions(
                stream_id,module,conversation_id,host_profile_id,room_name,participant_limit,state,
                idempotency_key,request_fingerprint,created_at_utc,expires_at_utc,version)
            VALUES(in_stream_id,in_module,in_conversation,in_profile,in_room_name,in_limit,'pending',
                in_idempotency,in_fingerprint,in_now,in_expires,1);
            INSERT INTO andril_chat.live_stream_participants(stream_id,profile_id,role,joined_at_utc)
            VALUES(in_stream_id,in_profile,'host',in_now);
            RETURN in_stream_id;
        EXCEPTION WHEN unique_violation THEN RETURN NULL;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.create_live_stream_session(uuid,uuid,varchar,uuid,uuid,varchar,uuid,text,integer,timestamptz,timestamptz) FROM PUBLIC;

        CREATE FUNCTION andril_chat.read_live_stream_session(
            in_subject uuid,in_module varchar,in_conversation uuid,in_profile uuid,in_stream uuid)
        RETURNS TABLE(stream_id uuid,module character varying,conversation_id uuid,host_profile_id uuid,
            room_name character varying,participant_limit integer,state character varying,version bigint,
            expires_at_utc timestamptz,started_at_utc timestamptz,ended_at_utc timestamptz)
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            SELECT s.stream_id,s.module,s.conversation_id,s.host_profile_id,s.room_name,s.participant_limit,
                   s.state,s.version,s.expires_at_utc,s.started_at_utc,s.ended_at_utc
            FROM andril_chat.live_stream_sessions s
            WHERE s.stream_id=in_stream AND s.module=in_module AND s.conversation_id=in_conversation
              AND andril_chat.operation_grant_matches(ARRAY['read_stream'],s.module,s.conversation_id,
                    in_profile,s.stream_id)
              AND andril_chat.participant_authorized(in_subject,in_module,in_profile) IS TRUE
              AND EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                  WHERE p.module=s.module AND p.conversation_id=s.conversation_id
                    AND p.module_profile_id=in_profile AND p.is_active);
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.read_live_stream_session(uuid,varchar,uuid,uuid,uuid) FROM PUBLIC;

        CREATE FUNCTION andril_chat.join_live_stream(
            in_subject uuid,in_module varchar,in_conversation uuid,in_profile uuid,in_stream uuid,in_now timestamptz)
        RETURNS varchar LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE s andril_chat.live_stream_sessions%ROWTYPE; participant_role varchar;
        BEGIN
            IF in_now IS NULL OR NOT isfinite(in_now)
               OR andril_chat.operation_grant_matches(ARRAY['join_stream'],in_module,in_conversation,
                    in_profile,in_stream) IS NOT TRUE
               OR andril_chat.participant_authorized(in_subject,in_module,in_profile) IS NOT TRUE
               OR NOT EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module=in_module AND p.conversation_id=in_conversation
                      AND p.module_profile_id=in_profile AND p.is_active) THEN RETURN NULL; END IF;
            SELECT * INTO s FROM andril_chat.live_stream_sessions x
                WHERE x.stream_id=in_stream AND x.module=in_module AND x.conversation_id=in_conversation FOR UPDATE;
            IF NOT FOUND OR s.state NOT IN ('pending','live') OR s.expires_at_utc<=in_now THEN RETURN NULL; END IF;
            participant_role := CASE WHEN s.host_profile_id=in_profile THEN 'host' ELSE 'viewer' END;
            IF participant_role='viewer' AND s.state<>'live' THEN RETURN NULL; END IF;
            IF EXISTS (SELECT 1 FROM andril_chat.live_stream_participants p
                WHERE p.stream_id=in_stream AND p.profile_id=in_profile AND p.revoked_at_utc IS NOT NULL) THEN RETURN NULL; END IF;
            IF EXISTS (SELECT 1 FROM andril_chat.live_stream_participants p
                WHERE p.stream_id=in_stream AND p.profile_id=in_profile
                  AND p.left_at_utc IS NULL AND p.revoked_at_utc IS NULL) THEN RETURN participant_role; END IF;
            IF (SELECT count(*) FROM andril_chat.live_stream_participants p
                WHERE p.stream_id=in_stream AND p.left_at_utc IS NULL AND p.revoked_at_utc IS NULL) >= s.participant_limit THEN RETURN NULL; END IF;
            INSERT INTO andril_chat.live_stream_participants(stream_id,profile_id,role,joined_at_utc,left_at_utc,revoked_at_utc,version)
            VALUES(in_stream,in_profile,participant_role,in_now,NULL,NULL,1)
            ON CONFLICT(stream_id,profile_id) DO UPDATE SET role=EXCLUDED.role,joined_at_utc=EXCLUDED.joined_at_utc,
                left_at_utc=NULL,version=andril_chat.live_stream_participants.version+1
                WHERE andril_chat.live_stream_participants.revoked_at_utc IS NULL;
            IF NOT FOUND THEN RETURN NULL; END IF;
            RETURN participant_role;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.join_live_stream(uuid,varchar,uuid,uuid,uuid,timestamptz) FROM PUBLIC;

        CREATE FUNCTION andril_chat.leave_live_stream(
            in_subject uuid,in_module varchar,in_conversation uuid,in_profile uuid,in_stream uuid,in_now timestamptz)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        BEGIN
            IF in_now IS NULL OR NOT isfinite(in_now)
               OR andril_chat.operation_grant_matches(ARRAY['leave_stream'],in_module,in_conversation,
                    in_profile,in_stream) IS NOT TRUE
               OR andril_chat.participant_authorized(in_subject,in_module,in_profile) IS NOT TRUE
               OR NOT EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module=in_module AND p.conversation_id=in_conversation
                      AND p.module_profile_id=in_profile AND p.is_active)
               OR EXISTS (SELECT 1 FROM andril_chat.live_stream_sessions s
                    WHERE s.stream_id=in_stream AND s.host_profile_id=in_profile) THEN RETURN false; END IF;
            UPDATE andril_chat.live_stream_participants p SET left_at_utc=COALESCE(p.left_at_utc,in_now),version=version+1
            FROM andril_chat.live_stream_sessions s
            WHERE s.stream_id=in_stream AND s.module=in_module AND s.conversation_id=in_conversation
              AND p.stream_id=s.stream_id AND p.profile_id=in_profile;
            RETURN FOUND;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.leave_live_stream(uuid,varchar,uuid,uuid,uuid,timestamptz) FROM PUBLIC;

        CREATE FUNCTION andril_chat.transition_live_stream(
            in_subject uuid,in_module varchar,in_conversation uuid,in_profile uuid,in_stream uuid,
            in_expected_version bigint,in_next_state varchar,in_now timestamptz)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE s andril_chat.live_stream_sessions%ROWTYPE;
        BEGIN
            IF in_expected_version<1 OR in_now IS NULL OR NOT isfinite(in_now)
               OR in_next_state NOT IN ('live','ended','revoked','expired','failed')
               OR andril_chat.operation_grant_matches(ARRAY['transition_stream'],in_module,in_conversation,
                    in_profile,in_stream,in_next_state) IS NOT TRUE
               OR andril_chat.participant_authorized(in_subject,in_module,in_profile) IS NOT TRUE
               OR NOT EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module=in_module AND p.conversation_id=in_conversation
                      AND p.module_profile_id=in_profile AND p.is_active) THEN RETURN false; END IF;
            SELECT * INTO s FROM andril_chat.live_stream_sessions x
                WHERE x.stream_id=in_stream AND x.module=in_module AND x.conversation_id=in_conversation FOR UPDATE;
            IF NOT FOUND OR s.version<>in_expected_version THEN RETURN false; END IF;
            IF s.host_profile_id<>in_profile
               AND NOT (in_next_state='expired' AND s.expires_at_utc<=in_now) THEN RETURN false; END IF;
            IF NOT ((s.state='pending' AND in_next_state IN ('live','ended','revoked','expired','failed'))
                OR (s.state='live' AND in_next_state IN ('ended','revoked','expired','failed'))) THEN RETURN false; END IF;
            IF in_next_state='live' AND s.expires_at_utc<=in_now THEN RETURN false; END IF;
            IF in_next_state='expired' AND s.expires_at_utc>in_now THEN RETURN false; END IF;
            UPDATE andril_chat.live_stream_sessions SET state=in_next_state,version=version+1,
                started_at_utc=CASE WHEN in_next_state='live' THEN in_now ELSE started_at_utc END,
                ended_at_utc=CASE WHEN in_next_state IN ('ended','revoked','expired','failed') THEN in_now ELSE NULL END
            WHERE stream_id=in_stream AND version=in_expected_version;
            IF in_next_state IN ('ended','revoked','expired','failed') THEN
                UPDATE andril_chat.live_stream_participants SET revoked_at_utc=COALESCE(revoked_at_utc,in_now),version=version+1
                WHERE stream_id=in_stream AND revoked_at_utc IS NULL;
            END IF;
            RETURN FOUND;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.transition_live_stream(uuid,varchar,uuid,uuid,uuid,bigint,varchar,timestamptz) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP POLICY IF EXISTS chat_stream_conversations_select ON andril_chat.conversations;
        DROP POLICY IF EXISTS chat_stream_participants_select ON andril_chat.conversation_participants;
        DO $drop_identity_policies$ BEGIN
            IF to_regclass('andril_identity.account_module_lifecycles') IS NOT NULL THEN
                EXECUTE 'DROP POLICY IF EXISTS chat_stream_lifecycle_select ON andril_identity.account_module_lifecycles';
            END IF;
            IF to_regclass('andril_identity.account_owner_states') IS NOT NULL THEN
                EXECUTE 'DROP POLICY IF EXISTS chat_stream_owner_state_select ON andril_identity.account_owner_states';
            END IF;
        END $drop_identity_policies$;
        DROP FUNCTION IF EXISTS andril_chat.transition_live_stream(uuid,varchar,uuid,uuid,uuid,bigint,varchar,timestamptz);
        DROP FUNCTION IF EXISTS andril_chat.leave_live_stream(uuid,varchar,uuid,uuid,uuid,timestamptz);
        DROP FUNCTION IF EXISTS andril_chat.join_live_stream(uuid,varchar,uuid,uuid,uuid,timestamptz);
        DROP FUNCTION IF EXISTS andril_chat.read_live_stream_session(uuid,varchar,uuid,uuid,uuid);
        DROP FUNCTION IF EXISTS andril_chat.create_live_stream_session(uuid,uuid,varchar,uuid,uuid,varchar,uuid,text,integer,timestamptz,timestamptz);
        DROP TABLE IF EXISTS andril_chat.live_stream_participants;
        DROP TABLE IF EXISTS andril_chat.live_stream_sessions;
        DELETE FROM andril_chat.operation_grants
            WHERE operation IN ('create_stream','read_stream','join_stream','leave_stream','transition_stream');
        ALTER TABLE andril_chat.operation_grants DROP CONSTRAINT operation_grants_operation_check;
        ALTER TABLE andril_chat.operation_grants ADD CONSTRAINT operation_grants_operation_check
            CHECK (operation IN ('list','create_direct','sync_group','append','read',
                'receipt','read_receipts','create_call','read_call','transition_call','webhook'));
        CREATE OR REPLACE FUNCTION andril_chat.issue_operation_grant(
            in_operation text, in_subject uuid, in_account uuid, in_module text, in_profile uuid,
            in_conversation uuid, in_resource uuid, in_resource_text text,
            in_resource_aux text, in_group uuid, in_backend_pid integer, in_transaction_id bigint)
        RETURNS uuid LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE issued uuid;
        BEGIN
            IF in_backend_pid IS NULL OR in_backend_pid < 1 OR in_transaction_id IS NULL OR in_transaction_id < 1
               OR in_operation NOT IN ('list','create_direct','sync_group','append','read','receipt',
                   'read_receipts','create_call','read_call','transition_call','webhook')
               OR (in_operation <> 'webhook' AND (in_subject IS NULL OR in_account IS NULL
                   OR in_module NOT IN ('learning','hobbies','social') OR in_profile IS NULL))
               OR (in_operation = 'webhook' AND (in_subject IS NOT NULL OR in_account IS NOT NULL
                   OR in_resource_text IS NULL OR in_resource_aux IS NULL)) THEN RETURN NULL; END IF;
            DELETE FROM andril_chat.operation_grants
             WHERE expires_at < clock_timestamp() - interval '1 minute';
            issued := gen_random_uuid();
            INSERT INTO andril_chat.operation_grants(token,operation,subject_id,account_id,module,actor_profile_id,
                conversation_id,resource_id,resource_text,resource_aux,group_id,backend_pid,transaction_id,expires_at)
            VALUES(issued,in_operation,in_subject,in_account,in_module,in_profile,in_conversation,in_resource,
                in_resource_text,in_resource_aux,in_group,in_backend_pid,in_transaction_id,
                clock_timestamp()+interval '15 seconds');
            RETURN issued;
        END;
        $fn$;
        """);
}
