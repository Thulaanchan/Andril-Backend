using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

/// <summary>Completes one server-issued self-context attempt and authorizes its
/// mock result at the same row-lock linearization point. No content is stored.</summary>
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261206100000_SocialMockResultAuthority")]
public partial class SocialMockResultAuthority : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION andril_social_ai.complete_self_mock_result(
            p_account uuid,p_profile uuid,p_conversation uuid,p_operation uuid,p_session uuid,p_epoch uuid,
            p_revision uuid,p_attempt uuid,p_digest bytea)
        RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        DECLARE subject uuid;
                stored andril_social_ai.consents%ROWTYPE;
                proof_key uuid;
        BEGIN
            subject:=nullif(current_setting('andril.subject',true),'')::uuid;
            IF subject IS NULL OR p_revision IS NULL OR p_attempt IS NULL OR p_digest IS NULL
                OR octet_length(p_digest)<>32
                OR nullif(current_setting('andril.account',true),'')::uuid IS DISTINCT FROM p_account
                OR current_setting('andril.module',true) IS DISTINCT FROM 'social'
                OR nullif(current_setting('andril.social_consent_session',true),'')::uuid IS DISTINCT FROM p_session
                OR NOT andril_social_ai.read_self_context(subject,p_account,p_profile,p_session,p_epoch,p_conversation,p_operation)
            THEN RETURN false; END IF;
            SELECT c.* INTO stored FROM andril_social_ai.consents c
                WHERE c.operation_id=p_operation AND c.account_id=p_account AND c.profile_id=p_profile
                    AND c.conversation_id=p_conversation AND c.session_epoch=p_session AND c.module_epoch=p_epoch
                    AND c.purpose_id='social-contextual-recommendation' AND c.purpose_version='v1'
                    AND c.scope_id='self' AND c.notice_revision='social-contextual-ai-notice-v1'
                FOR UPDATE;
            IF NOT FOUND OR stored.state<>3 OR stored.revision IS DISTINCT FROM p_revision
                OR stored.attempt_id IS DISTINCT FROM p_attempt OR stored.started_at_utc IS NULL
                OR stored.granted_at_utc IS NULL
                OR stored.started_at_utc>=stored.granted_at_utc+interval '5 minutes'
            THEN RETURN false; END IF;
            -- A deterministic, domain-separated journal key is unique to this attempt.
            proof_key:=encode(substring(sha256(convert_to(
                'self-mock-result/v1/'||p_operation::text||'/'||p_attempt::text,'UTF8')) from 1 for 16),'hex')::uuid;
            INSERT INTO andril_social_ai.consent_requests(operation_id,request_id,request_digest)
                VALUES(p_operation,proof_key,sha256(convert_to(
                    'self-mock-result-digest/v1/'||encode(p_digest,'hex'),'UTF8')))
                ON CONFLICT DO NOTHING;
            IF NOT FOUND THEN RETURN false; END IF;
            UPDATE andril_social_ai.consents c SET state=7,revision=gen_random_uuid()
                WHERE c.operation_id=p_operation;
            RETURN true;
        END $fn$;
        REVOKE ALL ON FUNCTION andril_social_ai.complete_self_mock_result(
            uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid,bytea) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION andril_social_ai.complete_self_mock_result(
            uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid,bytea);
        """);
}
