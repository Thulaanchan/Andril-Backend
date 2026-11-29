using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.FinancialAuthority;

[DbContext(typeof(FinancialAuthorityDbContext))]
[Migration("20261129160100_FinancialAuthorityWriters")]
public sealed class FinancialAuthorityWriters : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) => FinancialAuthorityDbContext.ConfigureModel(modelBuilder);

    protected override void Up(MigrationBuilder b) => b.Sql("""
        CREATE FUNCTION andril_security_authority.lock_account(p_subject uuid,p_account uuid) RETURNS void
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $lock$
        BEGIN
          IF p_subject IS NULL OR p_account IS NULL OR p_subject='00000000-0000-0000-0000-000000000000'
            OR p_account='00000000-0000-0000-0000-000000000000' THEN
            RAISE EXCEPTION 'Authority request denied' USING ERRCODE='42501';
          END IF;
          PERFORM pg_advisory_xact_lock(hashtextextended(p_subject::text,0));
          PERFORM set_config('andril.subject',p_subject::text,true);
          PERFORM set_config('andril.account',p_account::text,true);
          IF NOT EXISTS(SELECT 1 FROM andril_identity.accounts WHERE id=p_account AND supabase_user_id=p_subject) THEN
            RAISE EXCEPTION 'Authority request denied' USING ERRCODE='42501';
          END IF;
        END $lock$;

        -- Execute privilege is the initiating service boundary. Runtime readers
        -- receive no EXECUTE here and no table DML. Only the separately authorized
        -- provider synchronizer may submit verified provider events.
        CREATE FUNCTION andril_security_authority.apply_session_event(
          p_event uuid,p_subject uuid,p_account uuid,p_session uuid,p_operation text,p_expected bigint,
          p_expiry timestamptz,p_checkpoint text,p_actor text,p_decision text) RETURNS bigint
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $session$
        DECLARE r andril_security_authority.sessions%ROWTYPE;
          a andril_security_authority.change_audit%ROWTYPE;
          v_intent jsonb; v_now timestamptz; v_revision bigint;
        BEGIN
          PERFORM andril_security_authority.lock_account(p_subject,p_account);
          IF p_event IS NULL OR p_event='00000000-0000-0000-0000-000000000000'
            OR p_session IS NULL OR p_session='00000000-0000-0000-0000-000000000000'
            OR p_operation IS NULL OR p_operation NOT IN ('register','renew','revoke','invalidate')
            OR p_expected IS NULL OR p_expected<0 OR p_checkpoint IS NULL OR length(btrim(p_checkpoint))=0
            OR p_actor IS NULL OR length(btrim(p_actor))=0 OR p_decision IS NULL OR length(btrim(p_decision))=0 THEN
            RAISE EXCEPTION 'Authority request denied' USING ERRCODE='42501';
          END IF;
          v_intent=jsonb_build_object('subject',p_subject,'account',p_account,'session',p_session,'operation',p_operation,
            'expected',p_expected,'expiry',extract(epoch from p_expiry),'checkpoint',p_checkpoint,'actor',p_actor,'decision',p_decision);
          SELECT * INTO a FROM andril_security_authority.change_audit WHERE event_id=p_event;
          IF FOUND THEN
            IF a.source_kind<>'session' OR a.intent<>v_intent THEN
              RAISE EXCEPTION 'Authority event conflict' USING ERRCODE='40001'; END IF;
            RETURN a.revision;
          END IF;
          SELECT * INTO r FROM andril_security_authority.sessions WHERE session_id=p_session FOR UPDATE;
          IF (r.account_id IS NOT NULL AND r.account_id<>p_account) THEN
            RAISE EXCEPTION 'Authority request denied' USING ERRCODE='42501'; END IF;
          IF coalesce(r.revision,0)<>p_expected THEN
            RAISE EXCEPTION 'Authority revision conflict' USING ERRCODE='40001'; END IF;
          v_now=clock_timestamp(); v_revision=p_expected+1;
          IF p_operation IN ('register','renew') THEN
            IF r.revoked_at IS NOT NULL OR r.invalidated_at IS NOT NULL
              OR (p_operation='register' AND r.revision IS NOT NULL)
              OR (p_operation='renew' AND r.revision IS NULL)
              OR p_expiry IS NULL OR NOT isfinite(p_expiry) OR p_expiry<=v_now THEN
              RAISE EXCEPTION 'Authority request denied' USING ERRCODE='42501'; END IF;
          END IF;
          IF r.revision IS NULL THEN
            INSERT INTO andril_security_authority.sessions VALUES(p_session,p_account,v_now,p_expiry,
              CASE WHEN p_operation='revoke' THEN v_now END,CASE WHEN p_operation='invalidate' THEN v_now END,
              v_revision,v_now,p_checkpoint);
          ELSE
            UPDATE andril_security_authority.sessions SET
              expires_at=CASE WHEN p_operation='renew' THEN p_expiry ELSE expires_at END,
              revoked_at=CASE WHEN p_operation='revoke' THEN coalesce(revoked_at,v_now) ELSE revoked_at END,
              invalidated_at=CASE WHEN p_operation='invalidate' THEN coalesce(invalidated_at,v_now) ELSE invalidated_at END,
              revision=v_revision,provider_observed_at=v_now,provider_checkpoint=p_checkpoint WHERE session_id=p_session;
          END IF;
          INSERT INTO andril_security_authority.change_audit(event_id,account_id,source_kind,aggregate_id,previous_revision,
            revision,changed_at,actor_reference,decision_reference,intent)
            VALUES(p_event,p_account,'session',p_session,r.revision,v_revision,v_now,p_actor,p_decision,v_intent);
          RETURN v_revision;
        END $session$;

        -- Only an accepted M6/backend eligibility writer receives EXECUTE. This
        -- function creates no HTTP administration contract or default allow state.
        CREATE FUNCTION andril_security_authority.apply_eligibility_event(
          p_event uuid,p_subject uuid,p_account uuid,p_allowed boolean,p_expected bigint,p_actor text,p_decision text) RETURNS bigint
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $eligibility$
        DECLARE r andril_security_authority.wallet_read_eligibility%ROWTYPE;
          a andril_security_authority.change_audit%ROWTYPE;
          v_intent jsonb; v_now timestamptz; v_revision bigint; v_state text;
        BEGIN
          PERFORM andril_security_authority.lock_account(p_subject,p_account);
          IF p_event IS NULL OR p_event='00000000-0000-0000-0000-000000000000' OR p_allowed IS NULL
            OR p_expected IS NULL OR p_expected<0 OR p_actor IS NULL OR length(btrim(p_actor))=0
            OR p_decision IS NULL OR length(btrim(p_decision))=0 THEN
            RAISE EXCEPTION 'Authority request denied' USING ERRCODE='42501'; END IF;
          v_intent=jsonb_build_object('subject',p_subject,'account',p_account,'allowed',p_allowed,'expected',p_expected,
            'actor',p_actor,'decision',p_decision);
          SELECT * INTO a FROM andril_security_authority.change_audit WHERE event_id=p_event;
          IF FOUND THEN
            IF a.source_kind<>'eligibility' OR a.intent<>v_intent THEN
              RAISE EXCEPTION 'Authority event conflict' USING ERRCODE='40001'; END IF;
            RETURN a.revision;
          END IF;
          SELECT * INTO r FROM andril_security_authority.wallet_read_eligibility WHERE account_id=p_account FOR UPDATE;
          IF coalesce(r.revision,0)<>p_expected THEN
            RAISE EXCEPTION 'Authority revision conflict' USING ERRCODE='40001'; END IF;
          SELECT state INTO v_state FROM andril_identity.account_owner_states WHERE account_id=p_account;
          IF p_allowed AND v_state IS DISTINCT FROM 'Active' THEN
            RAISE EXCEPTION 'Authority request denied' USING ERRCODE='42501'; END IF;
          v_now=clock_timestamp(); v_revision=p_expected+1;
          INSERT INTO andril_security_authority.wallet_read_eligibility VALUES(p_account,p_allowed,v_revision,v_now,p_decision)
            ON CONFLICT(account_id) DO UPDATE SET wallet_read_allowed=excluded.wallet_read_allowed,
              revision=excluded.revision,changed_at=excluded.changed_at,decision_reference=excluded.decision_reference;
          INSERT INTO andril_security_authority.change_audit(event_id,account_id,source_kind,aggregate_id,previous_revision,
            revision,changed_at,actor_reference,decision_reference,intent)
            VALUES(p_event,p_account,'eligibility',p_account,r.revision,v_revision,v_now,p_actor,p_decision,v_intent);
          RETURN v_revision;
        END $eligibility$;
        REVOKE ALL ON ALL FUNCTIONS IN SCHEMA andril_security_authority FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder b) => b.Sql("""
        DO $retained$ BEGIN
          IF EXISTS(SELECT 1 FROM andril_security_authority.change_audit) THEN
            RAISE EXCEPTION 'Retained authority data prevents downgrade'; END IF;
        END $retained$;
        DROP FUNCTION andril_security_authority.apply_eligibility_event(uuid,uuid,uuid,boolean,bigint,text,text);
        DROP FUNCTION andril_security_authority.apply_session_event(uuid,uuid,uuid,uuid,text,bigint,timestamptz,text,text,text);
        DROP FUNCTION andril_security_authority.lock_account(uuid,uuid);
        """);
}
