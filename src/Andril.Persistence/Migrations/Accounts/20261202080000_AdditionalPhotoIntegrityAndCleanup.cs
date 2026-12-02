using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Accounts;

/// <summary>
/// Persists SHA-256 content digests and a durable retryable orphan-cleanup queue for
/// additional profile photos (`B04-T13`) using SQL-only RLS-enforced tables and minimized
/// `SECURITY DEFINER` helpers so restricted runtime roles never require broad table grants.
/// </summary>
[DbContext(typeof(AccountsDbContext))]
[Migration("20261202080000_AdditionalPhotoIntegrityAndCleanup")]
public partial class AdditionalPhotoIntegrityAndCleanup : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE andril_identity.additional_photo_digests (
                photo_id uuid PRIMARY KEY
                    REFERENCES andril_identity.profile_additional_photos(id) ON DELETE CASCADE,
                account_id uuid NOT NULL
                    REFERENCES andril_identity.accounts(id) ON DELETE RESTRICT,
                sha256_hex varchar(64) COLLATE "C" NOT NULL
                    CHECK (sha256_hex COLLATE "C" ~ '^[0-9A-Fa-f]{64}$'),
                recorded_at_utc timestamptz NOT NULL CHECK (isfinite(recorded_at_utc))
            );

            CREATE TABLE andril_identity.additional_photo_orphan_queue (
                id uuid PRIMARY KEY
                    CHECK (id <> '00000000-0000-0000-0000-000000000000'::uuid),
                object_key varchar(128) COLLATE "C" NOT NULL UNIQUE
                    CHECK (length(btrim(object_key)) > 0),
                attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
                next_attempt_at_utc timestamptz NOT NULL CHECK (isfinite(next_attempt_at_utc)),
                claimed_until_utc timestamptz NULL
                    CHECK (claimed_until_utc IS NULL OR isfinite(claimed_until_utc)),
                deleted_at_utc timestamptz NULL
                    CHECK (deleted_at_utc IS NULL OR isfinite(deleted_at_utc)),
                created_at_utc timestamptz NOT NULL CHECK (isfinite(created_at_utc))
            );

            CREATE INDEX ix_additional_photo_orphan_due
                ON andril_identity.additional_photo_orphan_queue(next_attempt_at_utc, id)
                WHERE deleted_at_utc IS NULL;

            DO $$
            DECLARE tbl text;
            BEGIN
                FOREACH tbl IN ARRAY ARRAY['additional_photo_digests', 'additional_photo_orphan_queue']
                LOOP
                    EXECUTE format('REVOKE ALL ON andril_identity.%I FROM PUBLIC', tbl);
                    EXECUTE format('ALTER TABLE andril_identity.%I ENABLE ROW LEVEL SECURITY', tbl);
                    EXECUTE format('ALTER TABLE andril_identity.%I FORCE ROW LEVEL SECURITY', tbl);
                    EXECUTE format('CREATE POLICY additional_photo_authority_owner ON andril_identity.%I TO CURRENT_USER USING (true) WITH CHECK (true)', tbl);
                END LOOP;
            END;
            $$;

            CREATE FUNCTION andril_identity.upsert_additional_photo_digest(
                p_photo_id uuid,
                p_account_id uuid,
                p_sha256_hex varchar,
                p_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF p_photo_id IS NULL OR p_account_id IS NULL
                   OR p_sha256_hex IS NULL OR p_sha256_hex COLLATE "C" !~ '^[0-9A-Fa-f]{64}$'
                   OR p_now IS NULL OR NOT isfinite(p_now) THEN
                    RETURN false;
                END IF;

                IF NOT EXISTS (
                    SELECT 1
                      FROM andril_identity.profile_additional_photos p
                     WHERE p.id = p_photo_id AND p.account_id = p_account_id
                ) THEN
                    RETURN false;
                END IF;

                INSERT INTO andril_identity.additional_photo_digests(photo_id, account_id, sha256_hex, recorded_at_utc)
                VALUES (p_photo_id, p_account_id, lower(p_sha256_hex), p_now)
                ON CONFLICT (photo_id) DO UPDATE SET
                    sha256_hex = EXCLUDED.sha256_hex,
                    recorded_at_utc = GREATEST(additional_photo_digests.recorded_at_utc, EXCLUDED.recorded_at_utc)
                WHERE additional_photo_digests.account_id = p_account_id;

                RETURN true;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.upsert_additional_photo_digest(uuid,uuid,varchar,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_identity.read_additional_photo_digest(
                p_photo_id uuid,
                p_account_id uuid)
            RETURNS varchar
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $fn$
                SELECT d.sha256_hex
                  FROM andril_identity.additional_photo_digests d
                 WHERE d.photo_id = p_photo_id AND d.account_id = p_account_id
                 LIMIT 1
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.read_additional_photo_digest(uuid,uuid) FROM PUBLIC;

            CREATE FUNCTION andril_identity.enqueue_additional_photo_orphan(
                p_queue_id uuid,
                p_object_key varchar,
                p_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF p_queue_id IS NULL OR p_queue_id = '00000000-0000-0000-0000-000000000000'::uuid
                   OR p_object_key IS NULL OR length(btrim(p_object_key)) = 0
                   OR p_now IS NULL OR NOT isfinite(p_now) THEN
                    RETURN false;
                END IF;

                INSERT INTO andril_identity.additional_photo_orphan_queue(
                    id, object_key, attempts, next_attempt_at_utc, claimed_until_utc, deleted_at_utc, created_at_utc)
                VALUES (
                    p_queue_id, btrim(p_object_key), 0, p_now, NULL, NULL, p_now)
                ON CONFLICT (object_key) DO NOTHING;

                RETURN true;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.enqueue_additional_photo_orphan(uuid,varchar,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_identity.claim_due_additional_photo_orphans(
                p_max integer,
                p_now timestamptz,
                p_claim_until timestamptz)
            RETURNS TABLE(id uuid, object_key varchar)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
                WITH due AS (
                    SELECT q.id
                      FROM andril_identity.additional_photo_orphan_queue q
                     WHERE q.deleted_at_utc IS NULL
                       AND q.next_attempt_at_utc <= p_now
                       AND (q.claimed_until_utc IS NULL OR q.claimed_until_utc <= p_now)
                     ORDER BY q.next_attempt_at_utc, q.id
                     LIMIT GREATEST(0, LEAST(p_max, 100))
                     FOR UPDATE SKIP LOCKED
                )
                UPDATE andril_identity.additional_photo_orphan_queue target
                   SET claimed_until_utc = p_claim_until,
                       attempts = target.attempts + 1
                  FROM due
                 WHERE target.id = due.id
                RETURNING target.id, target.object_key
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.claim_due_additional_photo_orphans(integer,timestamptz,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_identity.complete_additional_photo_orphan(
                p_id uuid,
                p_succeeded boolean,
                p_next_attempt timestamptz,
                p_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF p_id IS NULL OR p_now IS NULL OR NOT isfinite(p_now) THEN
                    RETURN false;
                END IF;

                IF p_succeeded THEN
                    UPDATE andril_identity.additional_photo_orphan_queue
                       SET deleted_at_utc = p_now,
                           claimed_until_utc = NULL
                     WHERE id = p_id AND deleted_at_utc IS NULL;
                ELSE
                    UPDATE andril_identity.additional_photo_orphan_queue
                       SET next_attempt_at_utc = GREATEST(COALESCE(p_next_attempt, p_now), p_now),
                           claimed_until_utc = NULL
                     WHERE id = p_id AND deleted_at_utc IS NULL;
                END IF;

                RETURN FOUND;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_identity.complete_additional_photo_orphan(uuid,boolean,timestamptz,timestamptz) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_identity.complete_additional_photo_orphan(uuid,boolean,timestamptz,timestamptz);
            DROP FUNCTION IF EXISTS andril_identity.claim_due_additional_photo_orphans(integer,timestamptz,timestamptz);
            DROP FUNCTION IF EXISTS andril_identity.enqueue_additional_photo_orphan(uuid,varchar,timestamptz);
            DROP FUNCTION IF EXISTS andril_identity.read_additional_photo_digest(uuid,uuid);
            DROP FUNCTION IF EXISTS andril_identity.upsert_additional_photo_digest(uuid,uuid,varchar,timestamptz);
            DROP TABLE IF EXISTS andril_identity.additional_photo_orphan_queue;
            DROP TABLE IF EXISTS andril_identity.additional_photo_digests;
            """);
    }
}
