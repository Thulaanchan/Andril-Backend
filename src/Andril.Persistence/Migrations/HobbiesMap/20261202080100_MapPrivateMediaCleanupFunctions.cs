using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.HobbiesMap;

/// <summary>
/// Minimized `SECURITY DEFINER` helpers to claim and mark expired unfinalized map capture
/// orphan reservations (>24h without linked contribution) without weakening `FORCE ROW LEVEL SECURITY`
/// on `andril_hobbies.map_private_media` (`B04-T14`).
/// </summary>
[DbContext(typeof(HobbiesMapDbContext))]
[Migration("20261202080100_MapPrivateMediaCleanupFunctions")]
public partial class MapPrivateMediaCleanupFunctions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION andril_hobbies.claim_due_map_private_media_orphans(
                in_max integer,
                in_cutoff timestamptz)
            RETURNS TABLE(
                media_id uuid,
                subject_id uuid,
                profile_id uuid,
                attraction_id uuid,
                session_id uuid,
                capture_challenge uuid,
                reserved_at timestamptz,
                upload_expires_at timestamptz,
                cleanup_claim uuid)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
                WITH due AS (
                    SELECT m.media_id,
                           md5(m.media_id::text || clock_timestamp()::text)::uuid AS claim_token
                      FROM andril_hobbies.map_private_media m
                     WHERE m.finalized_at IS NULL
                       AND m.cleaned_at IS NULL
                       AND m.cleanup_claim IS NULL
                       AND m.reserved_at <= in_cutoff
                       AND NOT EXISTS (
                           SELECT 1
                             FROM andril_hobbies.map_contributions c
                            WHERE c.capture_session_id = m.session_id
                       )
                     ORDER BY m.reserved_at, m.media_id
                     LIMIT GREATEST(0, LEAST(in_max, 100))
                     FOR UPDATE SKIP LOCKED
                )
                UPDATE andril_hobbies.map_private_media target
                   SET cleanup_claim = due.claim_token
                  FROM due
                 WHERE target.media_id = due.media_id
                RETURNING target.media_id,
                          target.subject_id,
                          target.profile_id,
                          target.attraction_id,
                          target.session_id,
                          target.capture_challenge,
                          target.reserved_at,
                          target.upload_expires_at,
                          target.cleanup_claim
            $fn$;
            REVOKE ALL ON FUNCTION andril_hobbies.claim_due_map_private_media_orphans(integer,timestamptz) FROM PUBLIC;

            CREATE FUNCTION andril_hobbies.mark_map_private_media_cleaned(
                in_media_id uuid,
                in_claim uuid,
                in_now timestamptz)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $fn$
            BEGIN
                IF in_media_id IS NULL OR in_claim IS NULL OR in_now IS NULL OR NOT isfinite(in_now) THEN
                    RETURN false;
                END IF;

                UPDATE andril_hobbies.map_private_media m
                   SET cleaned_at = in_now
                 WHERE m.media_id = in_media_id
                   AND m.cleanup_claim = in_claim
                   AND m.finalized_at IS NULL
                   AND m.cleaned_at IS NULL
                   AND NOT EXISTS (
                       SELECT 1
                         FROM andril_hobbies.map_contributions c
                        WHERE c.capture_session_id = m.session_id
                   );

                RETURN FOUND;
            END;
            $fn$;
            REVOKE ALL ON FUNCTION andril_hobbies.mark_map_private_media_cleaned(uuid,uuid,timestamptz) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_hobbies.mark_map_private_media_cleaned(uuid,uuid,timestamptz);
            DROP FUNCTION IF EXISTS andril_hobbies.claim_due_map_private_media_orphans(integer,timestamptz);
            """);
    }
}
