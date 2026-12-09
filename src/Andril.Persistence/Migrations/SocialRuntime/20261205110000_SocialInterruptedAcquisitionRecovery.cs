using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

/// <summary>Read the original explicit request for a selected context with no consent row.
/// No new evidence, offer, permission or provider attempt is created by this function.</summary>
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261205110000_SocialInterruptedAcquisitionRecovery")]
public partial class SocialInterruptedAcquisitionRecovery : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION andril_social_ai.read_interrupted_self_context(
            p_subject uuid,p_account uuid,p_profile uuid,p_session uuid,p_epoch uuid)
        RETURNS TABLE(conversation_id uuid,operation_id uuid,request_id uuid,evidence_id uuid)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        BEGIN
            IF NOT andril_social_ai.self_context_actor_current(p_subject,p_account,p_profile,p_session,p_epoch)
            THEN RETURN; END IF;
            RETURN QUERY SELECT c.conversation_id,c.operation_id,e.request_id,e.evidence_id
                FROM andril_social_ai.self_context_ownership c
                JOIN andril_social_ai.self_context_interactions e ON e.operation_id=c.operation_id
                WHERE c.account_id=p_account AND c.profile_id=p_profile
                    AND c.session_epoch=p_session AND c.module_epoch=p_epoch AND NOT c.closed
                    AND e.kind=1 AND e.request_id=c.create_request_id
                    AND e.notice_revision='social-contextual-ai-notice-v1' AND e.offer_revision IS NULL
                    AND NOT EXISTS (SELECT 1 FROM andril_social_ai.consents s WHERE s.operation_id=c.operation_id);
        END $fn$;
        REVOKE ALL ON FUNCTION andril_social_ai.read_interrupted_self_context(uuid,uuid,uuid,uuid,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION andril_social_ai.read_interrupted_self_context(uuid,uuid,uuid,uuid,uuid);
        """);
}
