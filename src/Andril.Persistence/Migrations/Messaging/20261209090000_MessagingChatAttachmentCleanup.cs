using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Messaging;

[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261209090000_MessagingChatAttachmentCleanup")]
public sealed class MessagingChatAttachmentCleanup : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE andril_chat.chat_attachments
            ADD COLUMN cleanup_complete boolean NOT NULL DEFAULT false,
            ADD COLUMN cleanup_attempt_count integer NOT NULL DEFAULT 0 CHECK (cleanup_attempt_count >= 0),
            ADD COLUMN cleanup_claim_until_utc timestamptz NULL
                CHECK (cleanup_claim_until_utc IS NULL OR isfinite(cleanup_claim_until_utc)),
            ADD COLUMN cleanup_next_attempt_utc timestamptz NULL
                CHECK (cleanup_next_attempt_utc IS NULL OR isfinite(cleanup_next_attempt_utc));

        CREATE FUNCTION andril_chat.reset_chat_attachment_cleanup_on_retry()
        RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS $fn$
        BEGIN
            IF OLD.state = 'rejected' AND NEW.state = 'initiated' THEN
                NEW.cleanup_complete := false;
                NEW.cleanup_attempt_count := 0;
                NEW.cleanup_claim_until_utc := NULL;
                NEW.cleanup_next_attempt_utc := NULL;
            END IF;
            RETURN NEW;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.reset_chat_attachment_cleanup_on_retry() FROM PUBLIC;
        CREATE TRIGGER chat_attachment_cleanup_retry_reset
            BEFORE UPDATE OF state ON andril_chat.chat_attachments
            FOR EACH ROW EXECUTE FUNCTION andril_chat.reset_chat_attachment_cleanup_on_retry();

        CREATE FUNCTION andril_chat.claim_due_chat_attachment_cleanup(in_limit integer, in_now timestamptz)
        RETURNS TABLE(attachment_id uuid, private_object_key varchar)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE bounded integer;
        DECLARE claimed record;
        BEGIN
            IF in_now IS NULL OR NOT isfinite(in_now) OR in_limit IS NULL OR in_limit < 1 THEN
                RETURN;
            END IF;
            bounded := least(in_limit, 100);
            FOR claimed IN
                WITH due AS (
                    SELECT a.attachment_id
                    FROM andril_chat.chat_attachments a
                    WHERE NOT a.cleanup_complete
                      AND (a.cleanup_next_attempt_utc IS NULL OR a.cleanup_next_attempt_utc <= in_now)
                      AND (a.cleanup_claim_until_utc IS NULL OR a.cleanup_claim_until_utc <= in_now)
                      AND (a.state IN ('rejected','expired')
                           OR (a.state IN ('initiated','quarantined') AND a.expires_at_utc <= in_now)
                           OR (a.state = 'clean' AND COALESCE(a.retention_until_utc, a.expires_at_utc) <= in_now))
                    ORDER BY COALESCE(a.retention_until_utc, a.expires_at_utc), a.attachment_id
                    FOR UPDATE SKIP LOCKED
                    LIMIT bounded
                )
                UPDATE andril_chat.chat_attachments a
                SET state = 'expired',
                    scan_state = CASE WHEN a.scan_state = 'clean' THEN 'rejected' ELSE a.scan_state END,
                    version = a.version + 1,
                    cleanup_attempt_count = a.cleanup_attempt_count + 1,
                    cleanup_claim_until_utc = in_now + interval '2 minutes'
                FROM due
                WHERE a.attachment_id = due.attachment_id
                RETURNING a.attachment_id, a.private_object_key
            LOOP
                attachment_id := claimed.attachment_id;
                private_object_key := claimed.private_object_key;
                RETURN NEXT;
            END LOOP;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.claim_due_chat_attachment_cleanup(integer,timestamptz) FROM PUBLIC;

        CREATE FUNCTION andril_chat.complete_chat_attachment_cleanup(
            in_attachment_id uuid, in_succeeded boolean, in_now timestamptz)
        RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
        DECLARE attempts integer;
        BEGIN
            IF in_attachment_id IS NULL OR in_succeeded IS NULL OR in_now IS NULL OR NOT isfinite(in_now) THEN
                RETURN false;
            END IF;
            SELECT a.cleanup_attempt_count INTO attempts
            FROM andril_chat.chat_attachments a
            WHERE a.attachment_id = in_attachment_id AND NOT a.cleanup_complete
              AND a.cleanup_claim_until_utc IS NOT NULL
            FOR UPDATE;
            IF NOT FOUND THEN
                RETURN false;
            END IF;
            UPDATE andril_chat.chat_attachments
            SET cleanup_complete = in_succeeded,
                cleanup_claim_until_utc = NULL,
                cleanup_next_attempt_utc = CASE WHEN in_succeeded THEN NULL ELSE
                    in_now + make_interval(secs => least(3600,
                        15 * (1 << least(greatest(attempts - 1, 0), 8)))) END
            WHERE attachment_id = in_attachment_id AND NOT cleanup_complete;
            RETURN FOUND;
        END;
        $fn$;
        REVOKE ALL ON FUNCTION andril_chat.complete_chat_attachment_cleanup(uuid,boolean,timestamptz) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER IF EXISTS chat_attachment_cleanup_retry_reset ON andril_chat.chat_attachments;
        DROP FUNCTION IF EXISTS andril_chat.reset_chat_attachment_cleanup_on_retry();
        DROP FUNCTION IF EXISTS andril_chat.complete_chat_attachment_cleanup(uuid,boolean,timestamptz);
        DROP FUNCTION IF EXISTS andril_chat.claim_due_chat_attachment_cleanup(integer,timestamptz);
        ALTER TABLE andril_chat.chat_attachments
            DROP COLUMN IF EXISTS cleanup_next_attempt_utc,
            DROP COLUMN IF EXISTS cleanup_claim_until_utc,
            DROP COLUMN IF EXISTS cleanup_attempt_count,
            DROP COLUMN IF EXISTS cleanup_complete;
        """);
}
