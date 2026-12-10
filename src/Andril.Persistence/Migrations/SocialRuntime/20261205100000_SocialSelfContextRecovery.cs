using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

/// <summary>Read the existing selected private context for a current session.
/// No new ownership rows, interaction evidence, offers or grants are created.</summary>
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261205100000_SocialSelfContextRecovery")]
public partial class SocialSelfContextRecovery : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION andril_social_ai.read_selected_self_context(
            p_subject uuid,p_account uuid,p_profile uuid,p_session uuid,p_epoch uuid)
        RETURNS TABLE(conversation_id uuid,operation_id uuid)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        BEGIN
            IF NOT andril_social_ai.self_context_actor_current(p_subject,p_account,p_profile,p_session,p_epoch)
            THEN RETURN; END IF;
            RETURN QUERY SELECT c.conversation_id,c.operation_id
                FROM andril_social_ai.self_context_ownership c
                WHERE c.account_id=p_account AND c.profile_id=p_profile
                    AND c.session_epoch=p_session AND c.module_epoch=p_epoch AND NOT c.closed;
        END $fn$;
        REVOKE ALL ON FUNCTION andril_social_ai.read_selected_self_context(uuid,uuid,uuid,uuid,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION andril_social_ai.read_selected_self_context(uuid,uuid,uuid,uuid,uuid);
        """);
}
