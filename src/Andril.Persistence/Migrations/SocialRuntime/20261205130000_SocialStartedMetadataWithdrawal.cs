using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

/// <summary>Canonical withdrawal also fences internal started metadata. The
/// consent-only runtime cannot start or dispatch attempts and never returns
/// their identifiers. External cancellation remains a separate authority.</summary>
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261205130000_SocialStartedMetadataWithdrawal")]
public partial class SocialStartedMetadataWithdrawal : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql(Definition(true));

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql(Definition(false));

    private static string Definition(bool fenceStarted) => """
        CREATE OR REPLACE FUNCTION andril_social_ai.operate_self_consent(
            p_account uuid,p_profile uuid,p_conversation uuid,p_operation uuid,p_session uuid,p_epoch uuid,
            p_action text,p_request uuid,p_offer uuid,p_evidence uuid)
        RETURNS TABLE(outcome text,consent_state integer,consent_revision uuid,offered_at timestamptz,
            granted_at timestamptz,started_at timestamptz,attempt uuid)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        DECLARE subject uuid;
                stored andril_social_ai.consents%ROWTYPE;
                prior_digest bytea;
                request_digest_value bytea;
                action_digest text;
                target integer;
                now_utc timestamptz;
                existing boolean;
        BEGIN
            outcome := 'Denied';
            subject := nullif(current_setting('andril.subject',true),'')::uuid;
            IF subject IS NULL OR p_action IS NULL
                OR nullif(current_setting('andril.account',true),'')::uuid IS DISTINCT FROM p_account
                OR current_setting('andril.module',true) IS DISTINCT FROM 'social'
                OR nullif(current_setting('andril.social_consent_session',true),'')::uuid IS DISTINCT FROM p_session
                OR NOT andril_social_ai.read_self_context(subject,p_account,p_profile,p_session,p_epoch,p_conversation,p_operation)
            THEN RETURN NEXT; RETURN; END IF;

            SELECT c.* INTO stored FROM andril_social_ai.consents c WHERE c.operation_id=p_operation FOR UPDATE;
            existing := FOUND;
            IF existing AND (stored.account_id IS DISTINCT FROM p_account OR stored.profile_id IS DISTINCT FROM p_profile
                OR stored.conversation_id IS DISTINCT FROM p_conversation OR stored.session_epoch IS DISTINCT FROM p_session
                OR stored.module_epoch IS DISTINCT FROM p_epoch OR stored.purpose_id<>'social-contextual-recommendation'
                OR stored.purpose_version<>'v1' OR stored.scope_id<>'self'
                OR stored.notice_revision<>'social-contextual-ai-notice-v1')
            THEN RETURN NEXT; RETURN; END IF;
            now_utc := clock_timestamp();
            IF existing AND stored.state=6 THEN outcome:='Revoked'; RETURN NEXT; RETURN; END IF;
            IF existing AND (stored.state=5 OR (stored.state=2 AND now_utc>=stored.granted_at_utc+interval '5 minutes')) THEN
                IF stored.state=2 AND p_action<>'peek' THEN
                    UPDATE andril_social_ai.consents c SET state=5,revision=gen_random_uuid()
                        WHERE c.operation_id=p_operation;
                END IF;
                outcome:='Expired'; RETURN NEXT; RETURN;
            END IF;
            IF p_action IN ('status','peek') THEN
                IF NOT existing OR p_request IS NOT NULL OR p_offer IS NOT NULL OR p_evidence IS NOT NULL
                    OR stored.state NOT IN (1,2,4)
                THEN RETURN NEXT; RETURN; END IF;
                outcome:='Status';
            ELSE
                IF p_request IS NULL OR p_request='00000000-0000-0000-0000-000000000000'::uuid THEN RETURN NEXT; RETURN; END IF;
                CASE p_action
                WHEN 'offer' THEN
                    IF p_offer IS NOT NULL OR p_evidence IS NULL THEN outcome:='Suppressed'; RETURN NEXT; RETURN; END IF;
                    action_digest:='offer:'||p_evidence::text;
                WHEN 'allow','not_now' THEN
                    IF p_offer IS NULL OR p_evidence IS NULL THEN RETURN NEXT; RETURN; END IF;
                    target:=CASE WHEN p_action='allow' THEN 2 ELSE 4 END;
                    action_digest:='decision:'||p_offer::text||':'||
                        CASE WHEN p_action='allow' THEN '1' ELSE '2' END||':'||p_evidence::text;
                WHEN 'withdraw' THEN
                    IF p_offer IS NOT NULL OR p_evidence IS NOT NULL THEN RETURN NEXT; RETURN; END IF;
                    action_digest:='withdraw';
                ELSE RETURN NEXT; RETURN;
                END CASE;
                request_digest_value:=sha256(convert_to(action_digest,'UTF8'));
                SELECT j.request_digest INTO prior_digest FROM andril_social_ai.consent_requests j
                    WHERE j.operation_id=p_operation AND j.request_id=p_request;
                IF FOUND THEN
                    IF existing AND prior_digest=request_digest_value AND stored.state IN (1,2,4) THEN
                        outcome:='AlreadyRecorded';
                    ELSE outcome:='Conflict'; RETURN NEXT; RETURN; END IF;
                ELSE
                    -- All writes, including journal and decision audit, succeed or roll back together.
                    BEGIN
                        IF p_action='offer' THEN
                            IF existing THEN outcome:='Conflict'; RETURN NEXT; RETURN; END IF;
                            IF NOT EXISTS (SELECT 1 FROM andril_social_ai.self_context_interactions e
                                WHERE e.evidence_id=p_evidence AND e.operation_id=p_operation AND e.request_id=p_request
                                    AND e.kind=1 AND e.offer_revision IS NULL AND e.notice_revision='social-contextual-ai-notice-v1')
                            THEN outcome:='Suppressed'; RETURN NEXT; RETURN; END IF;
                            INSERT INTO andril_social_ai.consents(operation_id,account_id,profile_id,conversation_id,session_epoch,module_epoch,
                                purpose_id,purpose_version,scope_id,notice_revision,state,revision,offered_at_utc)
                            VALUES(p_operation,p_account,p_profile,p_conversation,p_session,p_epoch,
                                'social-contextual-recommendation','v1','self','social-contextual-ai-notice-v1',1,gen_random_uuid(),now_utc);
                            outcome:='Offered';
                        ELSIF p_action IN ('allow','not_now') THEN
                            IF NOT existing OR stored.state<>1 OR stored.revision<>p_offer
                                OR NOT EXISTS (SELECT 1 FROM andril_social_ai.self_context_interactions e
                                    WHERE e.evidence_id=p_evidence AND e.operation_id=p_operation AND e.request_id=p_request
                                        AND e.kind=CASE WHEN p_action='allow' THEN 2 ELSE 3 END
                                        AND e.offer_revision=p_offer AND e.notice_revision=stored.notice_revision)
                            THEN RETURN NEXT; RETURN; END IF;
                            UPDATE andril_social_ai.consents c SET state=target,revision=gen_random_uuid(),
                                granted_at_utc=CASE WHEN target=2 THEN now_utc ELSE NULL END WHERE c.operation_id=p_operation;
                            INSERT INTO andril_social_ai.consent_decision_audit(event_id,operation_id,decision,purpose_version,occurred_at_utc)
                                VALUES(p_evidence,p_operation,CASE WHEN target=2 THEN 1 ELSE 2 END,'v1',now_utc);
                            outcome:='DecisionRecorded';
                        ELSE
                            IF NOT existing THEN RETURN NEXT; RETURN; END IF;
                            IF stored.state=7 THEN outcome:='CompletedWithdrawalPolicyPending'; RETURN NEXT; RETURN; END IF;
                            IF stored.state NOT IN (/*withdrawal_states*/) THEN RETURN NEXT; RETURN; END IF;
                            UPDATE andril_social_ai.consents c SET state=6,revision=gen_random_uuid() WHERE c.operation_id=p_operation;
                            outcome:='Withdrawn';
                        END IF;
                        INSERT INTO andril_social_ai.consent_requests(operation_id,request_id,request_digest,interaction_id)
                            VALUES(p_operation,p_request,request_digest_value,p_evidence);
                    EXCEPTION WHEN unique_violation THEN
                        outcome:='Conflict'; RETURN NEXT; RETURN;
                    END;
                    SELECT c.* INTO stored FROM andril_social_ai.consents c WHERE c.operation_id=p_operation;
                END IF;
            END IF;
            consent_state:=stored.state;
            consent_revision:=stored.revision;
            offered_at:=stored.offered_at_utc;
            granted_at:=stored.granted_at_utc;
            /*attempt_projection*/
            RETURN NEXT;
        END $fn$;
        """.Replace("/*withdrawal_states*/", fenceStarted ? "1,2,3,4" : "1,2,4")
            .Replace("/*attempt_projection*/", fenceStarted
                ? "IF outcome <> 'Withdrawn' THEN started_at:=stored.started_at_utc; attempt:=stored.attempt_id; END IF;"
                : "started_at:=stored.started_at_utc; attempt:=stored.attempt_id;");
}
