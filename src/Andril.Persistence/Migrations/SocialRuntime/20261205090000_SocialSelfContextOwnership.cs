using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

/// <summary>Private Social ownership and interaction metadata only. No public grants,
/// automatic provider admission, content storage, or new retention interval.</summary>
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261205090000_SocialSelfContextOwnership")]
public partial class SocialSelfContextOwnership : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE andril_social_ai.self_context_ownership (
            conversation_id uuid NOT NULL DEFAULT gen_random_uuid(),
            operation_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            previous_operation_id uuid UNIQUE REFERENCES andril_social_ai.self_context_ownership(operation_id),
            account_id uuid NOT NULL REFERENCES andril_identity.accounts(id) ON DELETE CASCADE,
            profile_id uuid NOT NULL,
            module varchar(16) NOT NULL DEFAULT 'social' CHECK(module='social'),
            session_epoch uuid NOT NULL,
            module_epoch uuid NOT NULL,
            create_request_id uuid NOT NULL,
            closed boolean NOT NULL DEFAULT false,
            CHECK(conversation_id <> '00000000-0000-0000-0000-000000000000'::uuid
                AND operation_id <> '00000000-0000-0000-0000-000000000000'::uuid
                AND session_epoch <> '00000000-0000-0000-0000-000000000000'::uuid
                AND module_epoch <> '00000000-0000-0000-0000-000000000000'::uuid
                AND create_request_id <> '00000000-0000-0000-0000-000000000000'::uuid),
            FOREIGN KEY(profile_id,module) REFERENCES andril_identity.private_module_profiles(id,module) ON DELETE CASCADE,
            UNIQUE(account_id,profile_id,session_epoch,module_epoch,create_request_id)
        );
        -- Conservative selection boundary: no automatic context switching.
        CREATE UNIQUE INDEX ux_social_self_context_selected
            ON andril_social_ai.self_context_ownership(account_id,profile_id,session_epoch,module_epoch)
            WHERE NOT closed;
        ALTER TABLE andril_social_ai.self_context_ownership ENABLE ROW LEVEL SECURITY;
        ALTER TABLE andril_social_ai.self_context_ownership FORCE ROW LEVEL SECURITY;
        CREATE POLICY self_context_owner ON andril_social_ai.self_context_ownership
            TO CURRENT_USER USING(true) WITH CHECK(true);
        REVOKE ALL ON andril_social_ai.self_context_ownership FROM PUBLIC;

        CREATE FUNCTION andril_social_ai.read_self_context_actor_epoch(
            p_subject uuid,p_account uuid,p_profile uuid,p_session uuid)
        RETURNS uuid LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        DECLARE result uuid;
                prior_account text;
                prior_subject text;
                prior_module text;
        BEGIN
            IF p_subject IS NULL OR p_account IS NULL OR p_profile IS NULL OR p_session IS NULL
            THEN RETURN NULL; END IF;
            PERFORM andril_social.social_safety_lock();
            PERFORM pg_advisory_xact_lock_shared(hashtextextended(p_subject::text,0));
            -- FORCE RLS applies even to the definer. Custom GUCs cannot be
            -- attached to the function declaration by the migration role.
            -- Use transaction-local settings and explicitly restore them.
            prior_account := coalesce(current_setting('andril.account',true),'');
            prior_subject := coalesce(current_setting('andril.subject',true),'');
            prior_module := coalesce(current_setting('andril.module',true),'');
            IF (prior_account<>'' AND prior_account<>p_account::text)
                OR (prior_subject<>'' AND prior_subject<>p_subject::text)
                OR (prior_module<>'' AND prior_module<>'social') THEN RETURN NULL; END IF;
            PERFORM set_config('andril.account',p_account::text,true);
            PERFORM set_config('andril.subject',p_subject::text,true);
            PERFORM set_config('andril.module','social',true);
            SELECT a.module_epoch INTO result
                FROM andril_social_ai.read_social_contextual_actor_state(p_subject) a
                JOIN andril_security_authority.sessions s ON s.account_id=a.account_id
                WHERE a.account_id=p_account AND a.profile_id=p_profile
                    AND a.is_adult AND a.is_opted_in AND a.is_active AND NOT a.is_restricted AND a.is_owner_active
                    AND s.session_id=p_session AND s.revoked_at IS NULL AND s.invalidated_at IS NULL
                    AND s.expires_at IS NOT NULL AND isfinite(s.expires_at) AND s.expires_at>clock_timestamp()
                    AND andril_social_ai.is_current_module_epoch(p_account,p_profile,a.module_epoch);
            PERFORM set_config('andril.account',prior_account,true);
            PERFORM set_config('andril.subject',prior_subject,true);
            PERFORM set_config('andril.module',prior_module,true);
            RETURN result;
        END $fn$;

        CREATE FUNCTION andril_social_ai.self_context_actor_current(
            p_subject uuid,p_account uuid,p_profile uuid,p_session uuid,p_epoch uuid)
        RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        BEGIN
            RETURN p_epoch IS NOT NULL AND coalesce(
                andril_social_ai.read_self_context_actor_epoch(p_subject,p_account,p_profile,p_session)=p_epoch,false);
        END $fn$;

        CREATE FUNCTION andril_social_ai.create_self_context(
            p_subject uuid,p_account uuid,p_profile uuid,p_session uuid,p_epoch uuid,p_request uuid)
        RETURNS TABLE(conversation_id uuid,operation_id uuid)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        BEGIN
            IF p_request IS NULL OR p_request='00000000-0000-0000-0000-000000000000'::uuid
                OR NOT andril_social_ai.self_context_actor_current(p_subject,p_account,p_profile,p_session,p_epoch)
            THEN RETURN; END IF;
            -- The safety lock serializes selection and epoch mutations. Reconcile exact
            -- request replay; neither replay nor a different request may revive closed scope.
            INSERT INTO andril_social_ai.self_context_ownership(account_id,profile_id,session_epoch,module_epoch,create_request_id)
                VALUES(p_account,p_profile,p_session,p_epoch,p_request) ON CONFLICT DO NOTHING;
            RETURN QUERY SELECT c.conversation_id,c.operation_id
                FROM andril_social_ai.self_context_ownership c
                WHERE c.account_id=p_account AND c.profile_id=p_profile AND c.session_epoch=p_session
                    AND c.module_epoch=p_epoch AND c.create_request_id=p_request AND c.previous_operation_id IS NULL AND NOT c.closed;
        END $fn$;

        CREATE FUNCTION andril_social_ai.read_self_context(
            p_subject uuid,p_account uuid,p_profile uuid,p_session uuid,p_epoch uuid,p_conversation uuid,p_operation uuid)
        RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        BEGIN
            IF NOT andril_social_ai.self_context_actor_current(p_subject,p_account,p_profile,p_session,p_epoch)
            THEN RETURN false; END IF;
            RETURN EXISTS (SELECT 1 FROM andril_social_ai.self_context_ownership c
                WHERE c.account_id=p_account AND c.profile_id=p_profile AND c.session_epoch=p_session
                    AND c.module_epoch=p_epoch AND c.conversation_id=p_conversation
                    AND c.operation_id=p_operation AND NOT c.closed);
        END $fn$;

        CREATE FUNCTION andril_social_ai.close_self_context(
            p_subject uuid,p_account uuid,p_profile uuid,p_session uuid,p_epoch uuid,p_conversation uuid,p_operation uuid)
        RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        BEGIN
            IF NOT andril_social_ai.read_self_context(p_subject,p_account,p_profile,p_session,p_epoch,p_conversation,p_operation)
            THEN RETURN false; END IF;
            -- Awaiting, unused and started consents must first undergo their canonical
            -- withdrawal/fence. This candidate never pretends to fence provider work.
            IF EXISTS (SELECT 1 FROM andril_social_ai.consents c
                WHERE c.operation_id=p_operation AND c.state IN (1,2,3)) THEN RETURN false; END IF;
            UPDATE andril_social_ai.self_context_ownership c SET closed=true
                WHERE c.account_id=p_account AND c.profile_id=p_profile AND c.session_epoch=p_session
                    AND c.module_epoch=p_epoch AND c.conversation_id=p_conversation
                    AND c.operation_id=p_operation AND NOT c.closed;
            RETURN FOUND;
        END $fn$;

        -- Event provenance is established by an authenticated, explicit action handler.
        -- No event ID, owner identity, conversation text or provider reference is supplied by clients.
        CREATE TABLE andril_social_ai.self_context_interactions (
            evidence_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            operation_id uuid NOT NULL REFERENCES andril_social_ai.self_context_ownership(operation_id) ON DELETE CASCADE,
            request_id uuid NOT NULL CHECK(request_id<>'00000000-0000-0000-0000-000000000000'::uuid),
            kind integer NOT NULL CHECK(kind IN (1,2,3)),
            notice_revision text NOT NULL CHECK(notice_revision='social-contextual-ai-notice-v1'),
            offer_revision uuid,
            CHECK((kind=1 AND offer_revision IS NULL) OR (kind IN (2,3) AND offer_revision IS NOT NULL
                AND offer_revision<>'00000000-0000-0000-0000-000000000000'::uuid)),
            UNIQUE(operation_id,request_id)
        );
        CREATE UNIQUE INDEX ux_self_context_explicit_event
            ON andril_social_ai.self_context_interactions(operation_id) WHERE kind=1;
        CREATE UNIQUE INDEX ux_self_context_decision_event
            ON andril_social_ai.self_context_interactions(operation_id,offer_revision) WHERE kind IN (2,3);
        ALTER TABLE andril_social_ai.self_context_interactions ENABLE ROW LEVEL SECURITY;
        ALTER TABLE andril_social_ai.self_context_interactions FORCE ROW LEVEL SECURITY;
        CREATE POLICY self_context_interaction_owner ON andril_social_ai.self_context_interactions
            TO CURRENT_USER USING(true) WITH CHECK(true);
        REVOKE ALL ON andril_social_ai.self_context_interactions FROM PUBLIC;

        CREATE FUNCTION andril_social_ai.record_self_interaction(
            p_subject uuid,p_account uuid,p_profile uuid,p_session uuid,p_epoch uuid,p_conversation uuid,p_operation uuid,
            p_request uuid,p_kind integer,p_notice text,p_offer uuid)
        RETURNS uuid LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        DECLARE prior andril_social_ai.self_context_interactions%ROWTYPE;
                recorded uuid;
        BEGIN
            IF p_request IS NULL OR p_request='00000000-0000-0000-0000-000000000000'::uuid
                OR p_kind IS NULL OR p_kind NOT IN (1,2,3)
                OR p_notice IS DISTINCT FROM 'social-contextual-ai-notice-v1'
                OR (p_kind=1 AND p_offer IS NOT NULL)
                OR (p_kind IN (2,3) AND (p_offer IS NULL OR p_offer='00000000-0000-0000-0000-000000000000'::uuid))
                OR NOT andril_social_ai.read_self_context(p_subject,p_account,p_profile,p_session,p_epoch,p_conversation,p_operation)
            THEN RETURN NULL; END IF;
            SELECT e.* INTO prior FROM andril_social_ai.self_context_interactions e
                WHERE e.operation_id=p_operation AND e.request_id=p_request;
            IF FOUND THEN
                IF prior.kind=p_kind AND prior.notice_revision=p_notice
                    AND prior.offer_revision IS NOT DISTINCT FROM p_offer THEN RETURN prior.evidence_id; END IF;
                RETURN NULL;
            END IF;
            IF p_kind=1 THEN
                IF EXISTS (SELECT 1 FROM andril_social_ai.consents c WHERE c.operation_id=p_operation)
                THEN RETURN NULL; END IF;
            ELSIF NOT EXISTS (SELECT 1 FROM andril_social_ai.consents c
                WHERE c.operation_id=p_operation AND c.account_id=p_account AND c.profile_id=p_profile
                    AND c.conversation_id=p_conversation AND c.session_epoch=p_session AND c.module_epoch=p_epoch
                    AND c.purpose_id='social-contextual-recommendation' AND c.purpose_version='v1' AND c.scope_id='self'
                    AND c.state=1 AND c.revision=p_offer AND c.notice_revision=p_notice)
            THEN RETURN NULL; END IF;
            INSERT INTO andril_social_ai.self_context_interactions(operation_id,request_id,kind,notice_revision,offer_revision)
                VALUES(p_operation,p_request,p_kind,p_notice,p_offer)
                ON CONFLICT DO NOTHING RETURNING evidence_id INTO recorded;
            RETURN recorded;
        END $fn$;

        CREATE FUNCTION andril_social_ai.read_self_interaction(p_subject uuid,p_evidence uuid)
        RETURNS TABLE(evidence_id uuid,account_id uuid,profile_id uuid,conversation_id uuid,operation_id uuid,
            session_epoch uuid,module_epoch uuid,request_id uuid,kind integer,notice_revision text,offer_revision uuid)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        DECLARE scope andril_social_ai.self_context_ownership%ROWTYPE;
        BEGIN
            PERFORM andril_social.social_safety_lock();
            SELECT c.* INTO scope FROM andril_social_ai.self_context_ownership c
                JOIN andril_social_ai.self_context_interactions e ON e.operation_id=c.operation_id
                WHERE e.evidence_id=p_evidence AND NOT c.closed;
            IF NOT FOUND OR NOT andril_social_ai.read_self_context(p_subject,scope.account_id,scope.profile_id,
                scope.session_epoch,scope.module_epoch,scope.conversation_id,scope.operation_id)
            THEN RETURN; END IF;
            RETURN QUERY SELECT e.evidence_id,scope.account_id,scope.profile_id,scope.conversation_id,scope.operation_id,
                scope.session_epoch,scope.module_epoch,e.request_id,e.kind,e.notice_revision,e.offer_revision
                FROM andril_social_ai.self_context_interactions e WHERE e.evidence_id=p_evidence;
        END $fn$;

        CREATE FUNCTION andril_social_ai.continue_self_context(
            p_subject uuid,p_account uuid,p_profile uuid,p_session uuid,p_epoch uuid,p_conversation uuid,
            p_previous uuid,p_request uuid)
        RETURNS TABLE(operation_id uuid,evidence_id uuid)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        DECLARE prior andril_social_ai.self_context_ownership%ROWTYPE;
                next_id uuid;
                event_id uuid;
        BEGIN
            IF p_request IS NULL OR p_request='00000000-0000-0000-0000-000000000000'::uuid
                OR NOT andril_social_ai.self_context_actor_current(p_subject,p_account,p_profile,p_session,p_epoch)
            THEN RETURN; END IF;
            -- Replay may recover only the still-selected successor of this exact request.
            SELECT c.* INTO prior FROM andril_social_ai.self_context_ownership c
                WHERE c.previous_operation_id=p_previous AND c.create_request_id=p_request AND c.account_id=p_account
                    AND c.profile_id=p_profile AND c.session_epoch=p_session AND c.module_epoch=p_epoch
                    AND c.conversation_id=p_conversation AND NOT c.closed;
            IF FOUND THEN
                RETURN QUERY SELECT prior.operation_id,e.evidence_id FROM andril_social_ai.self_context_interactions e
                    WHERE e.operation_id=prior.operation_id AND e.request_id=p_request AND e.kind=1;
                RETURN;
            END IF;
            IF NOT andril_social_ai.read_self_context(p_subject,p_account,p_profile,p_session,p_epoch,p_conversation,p_previous)
                OR EXISTS (SELECT 1 FROM andril_social_ai.self_context_ownership c
                    WHERE c.account_id=p_account AND c.profile_id=p_profile AND c.session_epoch=p_session
                        AND c.module_epoch=p_epoch AND c.create_request_id=p_request)
                OR NOT EXISTS (SELECT 1 FROM andril_social_ai.consents c
                    WHERE c.operation_id=p_previous AND c.account_id=p_account AND c.profile_id=p_profile
                        AND c.conversation_id=p_conversation AND c.session_epoch=p_session AND c.module_epoch=p_epoch
                        AND c.state IN (4,5,6,7,8))
            THEN RETURN; END IF;
            -- Keep conversation ID unchanged; a Not now decision still suppresses
            -- automatic offers. This explicit user request is the only new event.
            UPDATE andril_social_ai.self_context_ownership c SET closed=true WHERE c.operation_id=p_previous;
            INSERT INTO andril_social_ai.self_context_ownership(conversation_id,previous_operation_id,
                account_id,profile_id,session_epoch,module_epoch,create_request_id)
                VALUES(p_conversation,p_previous,p_account,p_profile,p_session,p_epoch,p_request)
                RETURNING self_context_ownership.operation_id INTO next_id;
            event_id := andril_social_ai.record_self_interaction(p_subject,p_account,p_profile,p_session,p_epoch,
                p_conversation,next_id,p_request,1,'social-contextual-ai-notice-v1',NULL);
            IF event_id IS NULL THEN RAISE EXCEPTION 'Self context continuation could not be recorded'; END IF;
            RETURN QUERY SELECT next_id,event_id;
        END $fn$;

        REVOKE ALL ON FUNCTION
            andril_social_ai.read_self_context_actor_epoch(uuid,uuid,uuid,uuid),
            andril_social_ai.self_context_actor_current(uuid,uuid,uuid,uuid,uuid),
            andril_social_ai.create_self_context(uuid,uuid,uuid,uuid,uuid,uuid),
            andril_social_ai.read_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid),
            andril_social_ai.close_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid),
            andril_social_ai.record_self_interaction(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid,integer,text,uuid),
            andril_social_ai.read_self_interaction(uuid,uuid),
            andril_social_ai.continue_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid)
            FROM PUBLIC;

        -- Function-only consent operation. The API first verifies current provider/session
        -- authority and sets exact transaction-local scope. The database independently
        -- checks ownership, local standing, event identity, revisions and the journal.
        -- This path intentionally cannot create Started attempts or disclose content.
        CREATE FUNCTION andril_social_ai.operate_self_consent(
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
                            IF stored.state NOT IN (1,2,4) THEN RETURN NEXT; RETURN; END IF;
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
            started_at:=stored.started_at_utc;
            attempt:=stored.attempt_id;
            RETURN NEXT;
        END $fn$;

        REVOKE ALL ON FUNCTION andril_social_ai.operate_self_consent(uuid,uuid,uuid,uuid,uuid,uuid,text,uuid,uuid,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE andril_social_ai.self_context_interactions, andril_social_ai.self_context_ownership
            IN ACCESS EXCLUSIVE MODE;
        DO $retained$ BEGIN
            IF EXISTS (SELECT 1 FROM andril_social_ai.self_context_interactions)
                OR EXISTS (SELECT 1 FROM andril_social_ai.self_context_ownership)
            THEN RAISE EXCEPTION 'Retained Social context metadata prevents downgrade'; END IF;
        END $retained$;
        DROP FUNCTION andril_social_ai.operate_self_consent(uuid,uuid,uuid,uuid,uuid,uuid,text,uuid,uuid,uuid);
        DROP FUNCTION andril_social_ai.continue_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid);
        DROP FUNCTION andril_social_ai.read_self_interaction(uuid,uuid);
        DROP FUNCTION andril_social_ai.record_self_interaction(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid,integer,text,uuid);
        DROP FUNCTION andril_social_ai.close_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid);
        DROP FUNCTION andril_social_ai.read_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid);
        DROP FUNCTION andril_social_ai.create_self_context(uuid,uuid,uuid,uuid,uuid,uuid);
        DROP FUNCTION andril_social_ai.self_context_actor_current(uuid,uuid,uuid,uuid,uuid);
        DROP FUNCTION andril_social_ai.read_self_context_actor_epoch(uuid,uuid,uuid,uuid);
        DROP TABLE andril_social_ai.self_context_interactions;
        DROP TABLE andril_social_ai.self_context_ownership;
        """);
}
