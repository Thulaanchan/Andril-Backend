using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

/// <summary>Internal attempt metadata candidate. No runtime grant, HTTP route, provider
/// admission, quota debit or content storage. Activation requires the existing
/// privacy, provider and lifecycle authorities to be integrated.</summary>
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261205120000_SocialAttemptMetadataAuthority")]
public partial class SocialAttemptMetadataAuthority : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION andril_social_ai.operate_self_attempt_metadata(
            p_account uuid,p_profile uuid,p_conversation uuid,p_operation uuid,p_session uuid,p_epoch uuid,
            p_action text,p_revision uuid,p_attempt uuid)
        RETURNS TABLE(attempt_id uuid,consent_revision uuid)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        DECLARE subject uuid;
                stored andril_social_ai.consents%ROWTYPE;
                now_utc timestamptz;
        BEGIN
            subject := nullif(current_setting('andril.subject',true),'')::uuid;
            IF subject IS NULL OR p_revision IS NULL OR p_revision='00000000-0000-0000-0000-000000000000'::uuid
                OR nullif(current_setting('andril.account',true),'')::uuid IS DISTINCT FROM p_account
                OR current_setting('andril.module',true) IS DISTINCT FROM 'social'
                OR nullif(current_setting('andril.social_consent_session',true),'')::uuid IS DISTINCT FROM p_session
                OR NOT andril_social_ai.read_self_context(subject,p_account,p_profile,p_session,p_epoch,p_conversation,p_operation)
            THEN RETURN; END IF;

            SELECT c.* INTO stored FROM andril_social_ai.consents c
                WHERE c.operation_id=p_operation AND c.account_id=p_account AND c.profile_id=p_profile
                    AND c.conversation_id=p_conversation AND c.session_epoch=p_session AND c.module_epoch=p_epoch
                    AND c.purpose_id='social-contextual-recommendation' AND c.purpose_version='v1'
                    AND c.scope_id='self' AND c.notice_revision='social-contextual-ai-notice-v1'
                FOR UPDATE;
            IF NOT FOUND OR stored.revision IS DISTINCT FROM p_revision THEN RETURN; END IF;
            now_utc:=clock_timestamp();
            IF p_action='issue' THEN
                -- The caller may not supply an attempt ID. The original grant is
                -- consumed atomically and can never be refreshed or reused.
                IF p_attempt IS NOT NULL OR stored.state<>2 OR stored.attempt_id IS NOT NULL
                    OR stored.granted_at_utc IS NULL OR now_utc<stored.granted_at_utc
                    OR now_utc>=stored.granted_at_utc+interval '5 minutes'
                THEN RETURN; END IF;
                UPDATE andril_social_ai.consents c SET state=3,revision=gen_random_uuid(),
                    started_at_utc=now_utc,attempt_id=gen_random_uuid()
                    WHERE c.operation_id=p_operation
                    RETURNING c.attempt_id,c.revision INTO attempt_id,consent_revision;
            ELSIF p_action IN ('check','fence') THEN
                IF stored.state<>3 OR p_attempt IS NULL OR stored.attempt_id IS DISTINCT FROM p_attempt
                    OR stored.started_at_utc IS NULL OR stored.granted_at_utc IS NULL
                    OR stored.started_at_utc<stored.granted_at_utc
                    OR stored.started_at_utc>=stored.granted_at_utc+interval '5 minutes'
                THEN RETURN; END IF;
                IF p_action='fence' THEN
                    -- Metadata revocation only. No claim of cancelling provider work.
                    UPDATE andril_social_ai.consents c SET state=6,revision=gen_random_uuid()
                        WHERE c.operation_id=p_operation
                        RETURNING c.attempt_id,c.revision INTO attempt_id,consent_revision;
                ELSE
                    attempt_id:=stored.attempt_id;
                    consent_revision:=stored.revision;
                END IF;
            ELSE RETURN;
            END IF;
            RETURN NEXT;
        END $fn$;
        REVOKE ALL ON FUNCTION andril_social_ai.operate_self_attempt_metadata(
            uuid,uuid,uuid,uuid,uuid,uuid,text,uuid,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION andril_social_ai.operate_self_attempt_metadata(uuid,uuid,uuid,uuid,uuid,uuid,text,uuid,uuid);
        """);
}
