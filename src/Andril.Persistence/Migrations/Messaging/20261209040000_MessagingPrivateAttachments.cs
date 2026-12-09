using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Messaging;

[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261209040000_MessagingPrivateAttachments")]
public sealed class MessagingPrivateAttachments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE andril_chat.operation_grants
            DROP CONSTRAINT operation_grants_operation_check;
        ALTER TABLE andril_chat.operation_grants ADD CONSTRAINT operation_grants_operation_check
            CHECK (operation IN ('list','create_direct','sync_group','append','read','receipt',
                'read_receipts','create_call','read_call','transition_call','webhook',
                'create_stream','read_stream','join_stream','leave_stream','transition_stream',
                'initiate_attachment','complete_attachment','read_attachment','associate_attachment'));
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
                   'create_stream','read_stream','join_stream','leave_stream','transition_stream',
                   'initiate_attachment','complete_attachment','read_attachment','associate_attachment')
               OR (in_operation <> 'webhook' AND (in_subject IS NULL OR in_account IS NULL
                   OR in_module NOT IN ('learning','hobbies','social') OR in_profile IS NULL))
               OR (in_operation = 'webhook' AND (in_subject IS NOT NULL OR in_account IS NOT NULL
                   OR in_resource_text IS NULL OR in_resource_aux IS NULL)) THEN RETURN NULL; END IF;
            DELETE FROM andril_chat.operation_grants WHERE expires_at < clock_timestamp() - interval '1 minute';
            issued := gen_random_uuid();
            INSERT INTO andril_chat.operation_grants(token,operation,subject_id,account_id,module,actor_profile_id,
                conversation_id,resource_id,resource_text,resource_aux,group_id,backend_pid,transaction_id,expires_at)
            VALUES(issued,in_operation,in_subject,in_account,in_module,in_profile,in_conversation,in_resource,
                in_resource_text,in_resource_aux,in_group,in_backend_pid,in_transaction_id,
                clock_timestamp()+interval '15 seconds');
            RETURN issued;
        END;
        $fn$;
        CREATE TABLE andril_chat.chat_attachments (
            attachment_id uuid PRIMARY KEY CHECK (attachment_id <> '00000000-0000-0000-0000-000000000000'::uuid),
            module character varying(16) COLLATE "C" NOT NULL
                CHECK (module IN ('learning', 'hobbies', 'social')),
            conversation_id uuid NOT NULL,
            owner_profile_id uuid NOT NULL CHECK (owner_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
            idempotency_key uuid NOT NULL CHECK (idempotency_key <> '00000000-0000-0000-0000-000000000000'::uuid),
            request_fingerprint character(64) COLLATE "C" NOT NULL CHECK (request_fingerprint ~ '^[0-9a-f]{64}$'),
            private_object_key character varying(512) COLLATE "C" NOT NULL UNIQUE
                CHECK (btrim(private_object_key) <> '' AND position('://' in private_object_key) = 0),
            original_file_name character varying(255) NOT NULL CHECK (btrim(original_file_name) <> ''),
            declared_media_type character varying(128) COLLATE "C" NOT NULL CHECK (btrim(declared_media_type) <> ''),
            detected_media_type character varying(128) COLLATE "C" NULL,
            byte_length bigint NOT NULL DEFAULT 0 CHECK (byte_length >= 0),
            sha256 character(64) COLLATE "C" NULL CHECK (sha256 IS NULL OR sha256 ~ '^[0-9a-f]{64}$'),
            state character varying(16) COLLATE "C" NOT NULL DEFAULT 'initiated'
                CHECK (state IN ('initiated', 'quarantined', 'clean', 'rejected', 'expired')),
            scan_state character varying(16) COLLATE "C" NOT NULL DEFAULT 'pending'
                CHECK (scan_state IN ('pending', 'clean', 'rejected', 'unavailable')),
            created_at_utc timestamptz NOT NULL CHECK (isfinite(created_at_utc)),
            expires_at_utc timestamptz NOT NULL CHECK (isfinite(expires_at_utc) AND expires_at_utc > created_at_utc),
            retention_until_utc timestamptz NULL CHECK (retention_until_utc IS NULL OR isfinite(retention_until_utc)),
            version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
            CONSTRAINT uq_chat_attachment_idempotency UNIQUE (module, conversation_id, owner_profile_id, idempotency_key),
            CONSTRAINT uq_chat_attachment_scope UNIQUE (attachment_id, module, conversation_id),
            CONSTRAINT fk_chat_attachment_conversation FOREIGN KEY (module, conversation_id)
                REFERENCES andril_chat.conversations(module, conversation_id) ON DELETE RESTRICT,
            CONSTRAINT fk_chat_attachment_owner FOREIGN KEY (module, conversation_id, owner_profile_id)
                REFERENCES andril_chat.conversation_participants(module, conversation_id, module_profile_id) ON DELETE RESTRICT,
            CONSTRAINT ck_chat_attachment_scan_gate CHECK ((state = 'clean') = (scan_state = 'clean')),
            CONSTRAINT ck_chat_attachment_quarantine_gate CHECK (state <> 'clean' OR
                (byte_length > 0 AND detected_media_type IS NOT NULL AND sha256 IS NOT NULL))
        );
        CREATE INDEX ix_chat_attachment_expiry ON andril_chat.chat_attachments(expires_at_utc)
            WHERE state IN ('initiated', 'quarantined');

        CREATE TABLE andril_chat.message_attachments (
            message_id uuid NOT NULL,
            attachment_id uuid NOT NULL,
            module character varying(16) COLLATE "C" NOT NULL,
            conversation_id uuid NOT NULL,
            associated_at_utc timestamptz NOT NULL CHECK (isfinite(associated_at_utc)),
            PRIMARY KEY (message_id, attachment_id),
            CONSTRAINT fk_chat_message_attachment_message FOREIGN KEY (message_id)
                REFERENCES andril_chat.messages(message_id) ON DELETE RESTRICT,
            CONSTRAINT fk_chat_message_attachment_scope FOREIGN KEY (attachment_id, module, conversation_id)
                REFERENCES andril_chat.chat_attachments(attachment_id, module, conversation_id) ON DELETE RESTRICT
        );
        REVOKE ALL ON andril_chat.chat_attachments, andril_chat.message_attachments FROM PUBLIC;
        ALTER TABLE andril_chat.chat_attachments ENABLE ROW LEVEL SECURITY;
        ALTER TABLE andril_chat.chat_attachments FORCE ROW LEVEL SECURITY;
        CREATE POLICY chat_attachments_owner ON andril_chat.chat_attachments
            FOR ALL TO CURRENT_USER USING (true) WITH CHECK (true);
        ALTER TABLE andril_chat.message_attachments ENABLE ROW LEVEL SECURITY;
        ALTER TABLE andril_chat.message_attachments FORCE ROW LEVEL SECURITY;
        CREATE POLICY message_attachments_owner ON andril_chat.message_attachments
            FOR ALL TO CURRENT_USER USING (true) WITH CHECK (true);

        CREATE POLICY chat_attachment_conversation_select ON andril_chat.conversations
            FOR SELECT TO CURRENT_USER USING (
                module = nullif(current_setting('andril.module',true),'')
                AND andril_chat.operation_grant_matches(
                    ARRAY['initiate_attachment','complete_attachment','read_attachment','associate_attachment'],
                    module,conversation_id,nullif(current_setting('andril.profile',true),'')::uuid)
                AND EXISTS (SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module=conversations.module AND p.conversation_id=conversations.conversation_id
                      AND p.module_profile_id=nullif(current_setting('andril.profile',true),'')::uuid AND p.is_active));
        CREATE POLICY chat_attachment_participant_select ON andril_chat.conversation_participants
            FOR SELECT TO CURRENT_USER USING (
                module = nullif(current_setting('andril.module',true),'')
                AND module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid AND is_active
                AND andril_chat.operation_grant_matches(
                    ARRAY['initiate_attachment','complete_attachment','read_attachment','associate_attachment'],
                    module,conversation_id,module_profile_id));
        CREATE POLICY chat_attachment_message_select ON andril_chat.messages
            FOR SELECT TO CURRENT_USER USING (
                module = nullif(current_setting('andril.module',true),'')
                AND sender_module_profile_id = nullif(current_setting('andril.profile',true),'')::uuid
                AND andril_chat.operation_grant_matches(
                    ARRAY['associate_attachment'],module,conversation_id,sender_module_profile_id));

        DO $attachment_identity_policies$ BEGIN
            IF to_regclass('andril_identity.account_module_lifecycles') IS NOT NULL THEN
                EXECUTE $sql$ CREATE POLICY chat_attachment_lifecycle_select
                    ON andril_identity.account_module_lifecycles FOR SELECT TO CURRENT_USER USING (
                        account_id = nullif(current_setting('andril.account',true),'')::uuid
                        AND module = nullif(current_setting('andril.module',true),'')
                        AND andril_chat.operation_grant_matches(
                            ARRAY['initiate_attachment','complete_attachment','read_attachment','associate_attachment'],
                            module,NULL,nullif(current_setting('andril.profile',true),'')::uuid)) $sql$;
            END IF;
            IF to_regclass('andril_identity.account_owner_states') IS NOT NULL THEN
                EXECUTE $sql$ CREATE POLICY chat_attachment_owner_state_select
                    ON andril_identity.account_owner_states FOR SELECT TO CURRENT_USER USING (
                        account_id = nullif(current_setting('andril.account',true),'')::uuid
                        AND andril_chat.operation_grant_matches(
                            ARRAY['initiate_attachment','complete_attachment','read_attachment','associate_attachment'],
                            nullif(current_setting('andril.module',true),''),NULL,
                            nullif(current_setting('andril.profile',true),'')::uuid)) $sql$;
            END IF;
        END $attachment_identity_policies$;

        CREATE FUNCTION andril_chat.initiate_chat_attachment(
            in_subject uuid,in_module varchar,in_conversation uuid,in_profile uuid,in_attachment uuid,
            in_idempotency uuid,in_fingerprint text,in_private_key varchar,in_file_name varchar,
            in_media_type varchar,in_now timestamptz,in_expires timestamptz)
        RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE existing andril_chat.chat_attachments%ROWTYPE;
        BEGIN
            IF in_subject IS NULL OR in_profile IS NULL OR in_attachment IS NULL OR in_idempotency IS NULL
               OR in_fingerprint !~ '^[0-9a-f]{64}$' OR in_module NOT IN ('learning','hobbies','social')
               OR in_private_key IS NULL OR in_private_key !~ '^quarantine/[0-9a-f]{32}$'
               OR in_file_name IS NULL OR length(btrim(in_file_name)) NOT BETWEEN 1 AND 255
               OR in_media_type IS NULL OR length(btrim(in_media_type)) NOT BETWEEN 1 AND 128
               OR in_now IS NULL OR in_expires IS NULL OR NOT isfinite(in_now) OR NOT isfinite(in_expires)
               OR in_expires<=in_now
               OR andril_chat.operation_grant_matches(ARRAY['initiate_attachment'],in_module,in_conversation,
                    in_profile,in_attachment,in_idempotency::text,in_fingerprint) IS NOT TRUE
               OR andril_chat.participant_authorized(in_subject,in_module,in_profile) IS NOT TRUE
               OR NOT EXISTS(SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module=in_module AND p.conversation_id=in_conversation
                      AND p.module_profile_id=in_profile AND p.is_active) THEN RETURN NULL; END IF;
            PERFORM pg_advisory_xact_lock(hashtextextended(in_module||':'||in_conversation::text||':'||
                in_profile::text||':'||in_idempotency::text,0));
            SELECT * INTO existing FROM andril_chat.chat_attachments a
                WHERE a.module=in_module AND a.conversation_id=in_conversation
                  AND a.owner_profile_id=in_profile AND a.idempotency_key=in_idempotency;
            IF FOUND THEN
                IF existing.request_fingerprint=in_fingerprint
                    AND existing.state IN ('initiated','quarantined','clean')
                    THEN RETURN existing.attachment_id; END IF;
                IF existing.request_fingerprint=in_fingerprint AND existing.state='rejected'
                    AND existing.scan_state='unavailable' THEN
                    UPDATE andril_chat.chat_attachments SET state='initiated',scan_state='pending',
                        detected_media_type=NULL,byte_length=0,sha256=NULL,
                        expires_at_utc=in_expires,retention_until_utc=NULL,version=version+1
                    WHERE attachment_id=existing.attachment_id;
                    RETURN existing.attachment_id;
                END IF;
                RETURN NULL;
            END IF;
            INSERT INTO andril_chat.chat_attachments(attachment_id,module,conversation_id,owner_profile_id,
                idempotency_key,request_fingerprint,private_object_key,original_file_name,declared_media_type,
                created_at_utc,expires_at_utc)
            VALUES(in_attachment,in_module,in_conversation,in_profile,in_idempotency,in_fingerprint,
                in_private_key,btrim(in_file_name),lower(btrim(in_media_type)),in_now,in_expires);
            RETURN in_attachment;
        EXCEPTION WHEN unique_violation THEN RETURN NULL;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.initiate_chat_attachment(uuid,varchar,uuid,uuid,uuid,uuid,text,varchar,varchar,varchar,timestamptz,timestamptz) FROM PUBLIC;

        CREATE FUNCTION andril_chat.mark_chat_attachment_quarantined(
            in_subject uuid,in_module varchar,in_conversation uuid,in_profile uuid,in_attachment uuid,in_now timestamptz)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        BEGIN
            IF in_now IS NULL OR NOT isfinite(in_now)
               OR andril_chat.operation_grant_matches(ARRAY['complete_attachment'],in_module,in_conversation,
                    in_profile,in_attachment) IS NOT TRUE
               OR andril_chat.participant_authorized(in_subject,in_module,in_profile) IS NOT TRUE
               OR NOT EXISTS(SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module=in_module AND p.conversation_id=in_conversation
                      AND p.module_profile_id=in_profile AND p.is_active) THEN RETURN false; END IF;
            UPDATE andril_chat.chat_attachments a SET state='quarantined',version=version+1
            WHERE a.attachment_id=in_attachment AND a.module=in_module AND a.conversation_id=in_conversation
              AND a.owner_profile_id=in_profile AND a.state='initiated' AND a.expires_at_utc>in_now;
            IF FOUND THEN RETURN true; END IF;
            RETURN EXISTS(SELECT 1 FROM andril_chat.chat_attachments a WHERE a.attachment_id=in_attachment
                AND a.module=in_module AND a.conversation_id=in_conversation AND a.owner_profile_id=in_profile
                AND a.state='quarantined' AND a.scan_state='pending');
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.mark_chat_attachment_quarantined(uuid,varchar,uuid,uuid,uuid,timestamptz) FROM PUBLIC;

        CREATE FUNCTION andril_chat.complete_chat_attachment(
            in_subject uuid,in_module varchar,in_conversation uuid,in_profile uuid,in_attachment uuid,
            in_detected_type varchar,in_byte_length bigint,in_sha256 text,in_scan_state varchar,in_now timestamptz,
            in_retention_until timestamptz)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE accepted boolean;
        BEGIN
            IF in_now IS NULL OR NOT isfinite(in_now) OR in_byte_length<0
               OR in_scan_state NOT IN ('clean','rejected','unavailable')
               OR (in_scan_state='clean' AND (in_retention_until IS NULL OR NOT isfinite(in_retention_until)
                   OR in_retention_until<=in_now))
               OR andril_chat.operation_grant_matches(ARRAY['complete_attachment'],in_module,in_conversation,
                    in_profile,in_attachment) IS NOT TRUE
               OR andril_chat.participant_authorized(in_subject,in_module,in_profile) IS NOT TRUE
               OR NOT EXISTS(SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module=in_module AND p.conversation_id=in_conversation
                      AND p.module_profile_id=in_profile AND p.is_active) THEN RETURN false; END IF;
            UPDATE andril_chat.chat_attachments a SET
                detected_media_type=lower(in_detected_type),byte_length=in_byte_length,sha256=in_sha256,
                state=CASE WHEN in_scan_state='clean' AND in_detected_type=a.declared_media_type
                    AND in_byte_length>0 AND in_sha256 ~ '^[0-9a-f]{64}$' THEN 'clean' ELSE 'rejected' END,
                scan_state=CASE WHEN in_scan_state='clean' AND in_detected_type=a.declared_media_type
                    AND in_byte_length>0 AND in_sha256 ~ '^[0-9a-f]{64}$' THEN 'clean'
                    WHEN in_scan_state='unavailable' THEN 'unavailable' ELSE 'rejected' END,
                expires_at_utc=CASE WHEN in_scan_state='clean' AND in_detected_type=a.declared_media_type
                    AND in_byte_length>0 AND in_sha256 ~ '^[0-9a-f]{64}$'
                    THEN in_retention_until ELSE a.expires_at_utc END,
                retention_until_utc=CASE WHEN in_scan_state='clean' AND in_detected_type=a.declared_media_type
                    AND in_byte_length>0 AND in_sha256 ~ '^[0-9a-f]{64}$'
                    THEN in_retention_until ELSE a.retention_until_utc END,
                version=version+1
            WHERE a.attachment_id=in_attachment AND a.module=in_module AND a.conversation_id=in_conversation
              AND a.owner_profile_id=in_profile AND a.state IN ('initiated','quarantined')
              AND a.expires_at_utc>in_now;
            RETURN FOUND;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.complete_chat_attachment(uuid,varchar,uuid,uuid,uuid,varchar,bigint,text,varchar,timestamptz,timestamptz) FROM PUBLIC;

        CREATE FUNCTION andril_chat.read_chat_attachment(
            in_subject uuid,in_module varchar,in_conversation uuid,in_profile uuid,in_attachment uuid)
        RETURNS TABLE(attachment_id uuid,module character varying,conversation_id uuid,owner_profile_id uuid,
            private_object_key character varying,original_file_name character varying,
            detected_media_type character varying,byte_length bigint,sha256 character,
            retention_until_utc timestamptz,version bigint)
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            SELECT a.attachment_id,a.module,a.conversation_id,a.owner_profile_id,a.private_object_key,
                   a.original_file_name,a.detected_media_type,a.byte_length,a.sha256,a.retention_until_utc,a.version
            FROM andril_chat.chat_attachments a
            WHERE a.attachment_id=in_attachment AND a.module=in_module AND a.conversation_id=in_conversation
              AND a.state='clean' AND a.scan_state='clean' AND a.expires_at_utc>clock_timestamp()
              AND (a.retention_until_utc IS NULL OR a.retention_until_utc>clock_timestamp())
              AND andril_chat.operation_grant_matches(ARRAY['read_attachment','associate_attachment'],
                    a.module,a.conversation_id,in_profile,a.attachment_id)
              AND andril_chat.participant_authorized(in_subject,in_module,in_profile) IS TRUE
              AND EXISTS(SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module=a.module AND p.conversation_id=a.conversation_id
                      AND p.module_profile_id=in_profile AND p.is_active);
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.read_chat_attachment(uuid,varchar,uuid,uuid,uuid) FROM PUBLIC;

        CREATE FUNCTION andril_chat.associate_chat_attachment(
            in_subject uuid,in_module varchar,in_conversation uuid,in_profile uuid,in_message uuid,
            in_attachment uuid,in_now timestamptz)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        BEGIN
            IF in_now IS NULL OR NOT isfinite(in_now)
               OR andril_chat.operation_grant_matches(ARRAY['associate_attachment'],in_module,in_conversation,
                    in_profile,in_attachment,in_message::text) IS NOT TRUE
               OR andril_chat.participant_authorized(in_subject,in_module,in_profile) IS NOT TRUE
               OR NOT EXISTS(SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module=in_module AND p.conversation_id=in_conversation
                      AND p.module_profile_id=in_profile AND p.is_active)
               OR NOT EXISTS(SELECT 1 FROM andril_chat.messages m WHERE m.message_id=in_message
                    AND m.module=in_module AND m.conversation_id=in_conversation
                    AND m.sender_module_profile_id=in_profile)
               OR NOT EXISTS(SELECT 1 FROM andril_chat.chat_attachments a WHERE a.attachment_id=in_attachment
                    AND a.module=in_module AND a.conversation_id=in_conversation AND a.owner_profile_id=in_profile
                    AND a.state='clean' AND a.scan_state='clean'
                    AND (a.retention_until_utc IS NULL OR a.retention_until_utc>in_now)) THEN RETURN false; END IF;
            INSERT INTO andril_chat.message_attachments(message_id,attachment_id,module,conversation_id,associated_at_utc)
            VALUES(in_message,in_attachment,in_module,in_conversation,in_now)
            ON CONFLICT(message_id,attachment_id) DO NOTHING;
            RETURN EXISTS(SELECT 1 FROM andril_chat.message_attachments ma WHERE ma.message_id=in_message
                AND ma.attachment_id=in_attachment AND ma.module=in_module AND ma.conversation_id=in_conversation);
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.associate_chat_attachment(uuid,varchar,uuid,uuid,uuid,uuid,timestamptz) FROM PUBLIC;

        CREATE FUNCTION andril_chat.require_clean_chat_attachment_link()
        RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM andril_chat.chat_attachments a
                JOIN andril_chat.messages m ON m.message_id = NEW.message_id
                WHERE a.attachment_id = NEW.attachment_id AND a.module = NEW.module
                  AND a.conversation_id = NEW.conversation_id
                  AND a.state = 'clean' AND a.scan_state = 'clean'
                  AND m.module = NEW.module AND m.conversation_id = NEW.conversation_id) THEN
                RAISE EXCEPTION 'chat attachment is not clean or message scope does not match'
                    USING ERRCODE = '23514';
            END IF;
            RETURN NEW;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.require_clean_chat_attachment_link() FROM PUBLIC;
        CREATE TRIGGER chat_message_attachment_clean_only
            BEFORE INSERT OR UPDATE ON andril_chat.message_attachments
            FOR EACH ROW EXECUTE FUNCTION andril_chat.require_clean_chat_attachment_link();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER IF EXISTS chat_message_attachment_clean_only ON andril_chat.message_attachments;
        DROP FUNCTION IF EXISTS andril_chat.require_clean_chat_attachment_link();
        DROP FUNCTION IF EXISTS andril_chat.associate_chat_attachment(uuid,varchar,uuid,uuid,uuid,uuid,timestamptz);
        DROP FUNCTION IF EXISTS andril_chat.read_chat_attachment(uuid,varchar,uuid,uuid,uuid);
        DROP FUNCTION IF EXISTS andril_chat.complete_chat_attachment(uuid,varchar,uuid,uuid,uuid,varchar,bigint,text,varchar,timestamptz,timestamptz);
        DROP FUNCTION IF EXISTS andril_chat.mark_chat_attachment_quarantined(uuid,varchar,uuid,uuid,uuid,timestamptz);
        DROP FUNCTION IF EXISTS andril_chat.initiate_chat_attachment(uuid,varchar,uuid,uuid,uuid,uuid,text,varchar,varchar,varchar,timestamptz,timestamptz);
        DROP POLICY IF EXISTS chat_attachment_message_select ON andril_chat.messages;
        DROP POLICY IF EXISTS chat_attachment_participant_select ON andril_chat.conversation_participants;
        DROP POLICY IF EXISTS chat_attachment_conversation_select ON andril_chat.conversations;
        DO $drop_attachment_identity_policies$ BEGIN
            IF to_regclass('andril_identity.account_module_lifecycles') IS NOT NULL THEN
                EXECUTE 'DROP POLICY IF EXISTS chat_attachment_lifecycle_select ON andril_identity.account_module_lifecycles';
            END IF;
            IF to_regclass('andril_identity.account_owner_states') IS NOT NULL THEN
                EXECUTE 'DROP POLICY IF EXISTS chat_attachment_owner_state_select ON andril_identity.account_owner_states';
            END IF;
        END $drop_attachment_identity_policies$;
        DROP TABLE IF EXISTS andril_chat.message_attachments;
        DROP TABLE IF EXISTS andril_chat.chat_attachments;
        DELETE FROM andril_chat.operation_grants
            WHERE operation IN ('initiate_attachment','complete_attachment','read_attachment','associate_attachment');
        ALTER TABLE andril_chat.operation_grants DROP CONSTRAINT operation_grants_operation_check;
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
            DELETE FROM andril_chat.operation_grants WHERE expires_at < clock_timestamp() - interval '1 minute';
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
