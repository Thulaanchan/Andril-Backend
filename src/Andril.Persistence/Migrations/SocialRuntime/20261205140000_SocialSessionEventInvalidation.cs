using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

/// <summary>Fence self-context metadata in the same transaction as a persisted
/// M2 session termination event. No user-session impersonation, provider call,
/// new runtime privilege, or additional audit content.</summary>
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261205140000_SocialSessionEventInvalidation")]
public partial class SocialSessionEventInvalidation : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION andril_social_ai.fence_terminated_session_context() RETURNS trigger
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        BEGIN
            -- The M2 writer holds its exclusive subject advisory lock and has
            -- already persisted the session transition before inserting its audit.
            -- Do not acquire the Social safety lock here: consent transactions
            -- acquire Social safety before the shared M2 subject lock.
            IF NEW.source_kind <> 'session'
                OR coalesce(NEW.intent->>'operation','') NOT IN ('revoke','invalidate')
                OR NOT EXISTS (
                    SELECT 1 FROM andril_security_authority.sessions s
                    WHERE s.account_id=NEW.account_id AND s.session_id=NEW.aggregate_id
                        AND s.revision=NEW.revision
                        AND (s.revoked_at IS NOT NULL OR s.invalidated_at IS NOT NULL))
            THEN RETURN NULL; END IF;

            -- The existing Logout reason denotes termination of this session,
            -- including M2 invalidation. Do not infer account deletion or switch.
            WITH revoked AS (
                UPDATE andril_social_ai.consents c SET state=6,revision=gen_random_uuid()
                WHERE c.account_id=NEW.account_id AND c.session_epoch=NEW.aggregate_id
                    AND c.state IN (1,2,3)
                    AND c.purpose_id='social-contextual-recommendation'
                    AND c.purpose_version='v1' AND c.scope_id='self'
                    AND EXISTS (SELECT 1 FROM andril_social_ai.self_context_ownership o
                        WHERE o.operation_id=c.operation_id AND o.account_id=c.account_id
                            AND o.profile_id=c.profile_id AND o.conversation_id=c.conversation_id
                            AND o.session_epoch=c.session_epoch AND o.module_epoch=c.module_epoch)
                RETURNING c.operation_id
            )
            INSERT INTO andril_social_ai.consent_invalidations(event_id,operation_id,reason)
                SELECT gen_random_uuid(),revoked.operation_id,2 FROM revoked;
            RETURN NULL;
        END $fn$;
        REVOKE ALL ON FUNCTION andril_social_ai.fence_terminated_session_context() FROM PUBLIC;
        CREATE TRIGGER social_ai_session_termination
            AFTER INSERT ON andril_security_authority.change_audit
            FOR EACH ROW WHEN (NEW.source_kind='session')
            EXECUTE FUNCTION andril_social_ai.fence_terminated_session_context();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER social_ai_session_termination ON andril_security_authority.change_audit;
        DROP FUNCTION andril_social_ai.fence_terminated_session_context();
        """);
}
