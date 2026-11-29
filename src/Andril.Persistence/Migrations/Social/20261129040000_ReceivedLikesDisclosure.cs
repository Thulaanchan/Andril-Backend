using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Social;

// SQL-only additive boundary over existing interests. No ORM model change or runtime grant.
[DbContext(typeof(SocialDbContext))]
[Migration("20261129040000_ReceivedLikesDisclosure")]
public sealed class ReceivedLikesDisclosure : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        SELECT andril_social.social_safety_lock();
        ALTER TABLE andril_social.social_directional_interests
            ADD COLUMN decision_revision uuid NOT NULL DEFAULT gen_random_uuid();

        CREATE TABLE andril_social.received_like_legacy_pairs (
            first_profile_id uuid NOT NULL, second_profile_id uuid NOT NULL,
            module varchar(16) NOT NULL DEFAULT 'social' CHECK (module='social'),
            PRIMARY KEY(first_profile_id,second_profile_id), CHECK(first_profile_id<second_profile_id),
            FOREIGN KEY(first_profile_id,module) REFERENCES andril_identity.private_module_profiles(id,module),
            FOREIGN KEY(second_profile_id,module) REFERENCES andril_identity.private_module_profiles(id,module)
        );
        -- A current row cannot reconstruct overwritten prior passes. Preserve that
        -- uncertainty, not a fabricated pass. Ambiguous legacy pairs fail closed.
        INSERT INTO andril_social.received_like_legacy_pairs(first_profile_id,second_profile_id)
            SELECT DISTINCT LEAST(actor_profile_id,target_profile_id),GREATEST(actor_profile_id,target_profile_id)
            FROM andril_social.social_directional_interests;

        CREATE TABLE andril_social.social_pass_history (
            actor_profile_id uuid NOT NULL, target_profile_id uuid NOT NULL,
            module varchar(16) NOT NULL DEFAULT 'social' CHECK(module='social'),
            first_observed_at_utc timestamptz NOT NULL DEFAULT clock_timestamp() CHECK(isfinite(first_observed_at_utc)),
            PRIMARY KEY(actor_profile_id,target_profile_id), CHECK(actor_profile_id<>target_profile_id),
            FOREIGN KEY(actor_profile_id,module) REFERENCES andril_identity.private_module_profiles(id,module),
            FOREIGN KEY(target_profile_id,module) REFERENCES andril_identity.private_module_profiles(id,module)
        );
        INSERT INTO andril_social.social_pass_history(actor_profile_id,target_profile_id)
            SELECT actor_profile_id,target_profile_id FROM andril_social.social_directional_interests WHERE NOT is_positive;

        CREATE TABLE andril_social.social_disclosure_acknowledgements (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(), profile_id uuid NOT NULL,
            module varchar(16) NOT NULL DEFAULT 'social' CHECK(module='social'),
            policy_version text NOT NULL CHECK(policy_version='AND-M5-LEAD-RECEIVED-LIKES-20261129-01'),
            module_epoch uuid NOT NULL, revision uuid NOT NULL DEFAULT gen_random_uuid(),
            acknowledged_at_utc timestamptz NOT NULL DEFAULT clock_timestamp() CHECK(isfinite(acknowledged_at_utc)),
            FOREIGN KEY(profile_id,module) REFERENCES andril_identity.private_module_profiles(id,module),
            CONSTRAINT uq_social_disclosure_ack_scope UNIQUE(profile_id,policy_version,module_epoch)
        );
        CREATE TABLE andril_social.social_interest_disclosures (
            revision uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            actor_profile_id uuid NOT NULL, target_profile_id uuid NOT NULL,
            module varchar(16) NOT NULL DEFAULT 'social' CHECK(module='social'),
            decision_revision uuid NOT NULL, acknowledgement_id uuid NOT NULL,
            acknowledgement_revision uuid NOT NULL,
            policy_version text NOT NULL CHECK(policy_version='AND-M5-LEAD-RECEIVED-LIKES-20261129-01'),
            sender_epoch uuid NOT NULL, recipient_epoch uuid NOT NULL,
            safety_revision bigint NOT NULL CHECK(safety_revision>=0),
            recorded_at_utc timestamptz NOT NULL CHECK(isfinite(recorded_at_utc)),
            CHECK(actor_profile_id<>target_profile_id),
            UNIQUE(actor_profile_id,target_profile_id,decision_revision),
            FOREIGN KEY(actor_profile_id,target_profile_id) REFERENCES andril_social.social_directional_interests(actor_profile_id,target_profile_id),
            FOREIGN KEY(acknowledgement_id) REFERENCES andril_social.social_disclosure_acknowledgements(id)
        );
        CREATE INDEX ix_received_like_disclosures_target ON andril_social.social_interest_disclosures
            (target_profile_id,recorded_at_utc DESC,actor_profile_id DESC);
        DO $roles$
        DECLARE name text;
        BEGIN
            FOREACH name IN ARRAY ARRAY['received_like_legacy_pairs','social_pass_history',
                'social_disclosure_acknowledgements','social_interest_disclosures'] LOOP
                EXECUTE format('REVOKE ALL ON andril_social.%I FROM PUBLIC',name);
                EXECUTE format('ALTER TABLE andril_social.%I ENABLE ROW LEVEL SECURITY',name);
                EXECUTE format('ALTER TABLE andril_social.%I FORCE ROW LEVEL SECURITY',name);
                EXECUTE format('CREATE POLICY received_like_authority ON andril_social.%I TO CURRENT_USER USING(true) WITH CHECK(true)',name);
            END LOOP;
        END;
        $roles$;

        CREATE FUNCTION andril_social.preserve_received_like_evidence() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $guard$
        BEGIN RAISE EXCEPTION 'Disclosure evidence is immutable' USING ERRCODE='42501'; END;
        $guard$;
        DO $guards$
        DECLARE name text;
        BEGIN
            FOREACH name IN ARRAY ARRAY['received_like_legacy_pairs','social_pass_history',
                'social_disclosure_acknowledgements','social_interest_disclosures'] LOOP
                EXECUTE format('CREATE TRIGGER preserve_received_evidence BEFORE UPDATE OR DELETE ON andril_social.%I FOR EACH ROW EXECUTE FUNCTION andril_social.preserve_received_like_evidence()',name);
                EXECUTE format('CREATE TRIGGER preserve_received_evidence_truncate BEFORE TRUNCATE ON andril_social.%I FOR EACH STATEMENT EXECUTE FUNCTION andril_social.preserve_received_like_evidence()',name);
            END LOOP;
        END;
        $guards$;
        CREATE FUNCTION andril_social.track_interest_disclosure_revision() RETURNS trigger
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $track$
        BEGIN
            PERFORM andril_social.social_safety_lock();
            IF TG_OP='INSERT' THEN NEW.decision_revision:=gen_random_uuid();
            ELSIF (NEW.actor_profile_id,NEW.target_profile_id,NEW.module,NEW.is_positive)
                IS DISTINCT FROM (OLD.actor_profile_id,OLD.target_profile_id,OLD.module,OLD.is_positive)
                THEN NEW.decision_revision:=gen_random_uuid();
            ELSE NEW.decision_revision:=OLD.decision_revision; END IF;
            IF NOT NEW.is_positive THEN
                INSERT INTO andril_social.social_pass_history(actor_profile_id,target_profile_id)
                    VALUES(NEW.actor_profile_id,NEW.target_profile_id) ON CONFLICT DO NOTHING;
            END IF;
            RETURN NEW;
        END;
        $track$;
        CREATE TRIGGER social_interest_disclosure_revision BEFORE INSERT OR UPDATE
            ON andril_social.social_directional_interests FOR EACH ROW
            EXECUTE FUNCTION andril_social.track_interest_disclosure_revision();

        -- Reuse the accepted Social module epoch source: M2 lifecycle and opt-in
        -- changes rotate it, including opt-out/reactivation ABA. No AI consent grant.
        CREATE FUNCTION andril_social.received_like_epoch(profile_key uuid) RETURNS uuid
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $epoch$
            SELECT epoch.epoch FROM andril_social_ai.module_epochs epoch
            JOIN andril_identity.private_module_profiles profile ON profile.account_id=epoch.account_id AND profile.module='social'
            WHERE profile.id=profile_key AND andril_social_ai.is_current_module_epoch(epoch.account_id,profile_key,epoch.epoch);
        $epoch$;
        CREATE FUNCTION andril_social.received_like_pair_revision(first_key uuid,second_key uuid) RETURNS bigint
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $revision$
            SELECT coalesce(max(a.sequence),0) FROM andril_social.social_safety_audit a
            WHERE a.module='social' AND a.target_profile_id IN(first_key,second_key)
                AND (a.action IN('restrict','clear') OR a.actor_account_id IN(
                    SELECT p.account_id FROM andril_identity.private_module_profiles p
                    WHERE p.id IN(first_key,second_key) AND p.module='social'));
        $revision$;

        CREATE FUNCTION andril_social.acknowledge_received_like_disclosure(actor uuid,version text,acknowledged boolean)
        RETURNS TABLE(id uuid,policy_version text,acknowledged_at_utc timestamptz,revision uuid)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $ack$
        DECLARE current_epoch uuid;
        BEGIN
            PERFORM andril_social.social_safety_lock();
            IF acknowledged IS NOT TRUE OR version IS DISTINCT FROM 'AND-M5-LEAD-RECEIVED-LIKES-20261129-01'
                OR andril_social.questionnaire_owner_visible(actor) IS NOT TRUE
                OR NOT EXISTS(SELECT FROM andril_social.read_social_matching_evidence(actor,actor,1)) THEN
                RAISE EXCEPTION 'Disclosure acknowledgement denied' USING ERRCODE='42501';
            END IF;
            current_epoch:=andril_social.received_like_epoch(actor);
            IF current_epoch IS NULL THEN RAISE EXCEPTION 'Disclosure authority unavailable' USING ERRCODE='42501'; END IF;
            INSERT INTO andril_social.social_disclosure_acknowledgements(profile_id,policy_version,module_epoch)
                VALUES(actor,version,current_epoch) ON CONFLICT ON CONSTRAINT uq_social_disclosure_ack_scope DO NOTHING;
            RETURN QUERY SELECT a.id,a.policy_version,a.acknowledged_at_utc,a.revision
                FROM andril_social.social_disclosure_acknowledgements a
                WHERE a.profile_id=actor AND a.policy_version=version AND a.module_epoch=current_epoch;
        END;
        $ack$;

        CREATE FUNCTION andril_social.authorize_received_like(actor uuid,target uuid,acknowledgement uuid,version text) RETURNS void
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $authorize$
        DECLARE ack andril_social.social_disclosure_acknowledgements%ROWTYPE;
        DECLARE old_interest andril_social.social_directional_interests%ROWTYPE;
        DECLARE sender_epoch uuid;
        DECLARE recipient_epoch uuid;
        DECLARE now_utc timestamptz;
        DECLARE decision uuid;
        BEGIN
            PERFORM andril_social.social_safety_lock();
            IF actor IS NULL OR target IS NULL OR actor=target
                OR version IS DISTINCT FROM 'AND-M5-LEAD-RECEIVED-LIKES-20261129-01'
                OR andril_social.questionnaire_owner_visible(actor) IS NOT TRUE
                OR NOT EXISTS(SELECT FROM andril_social.read_social_matching_evidence(actor,actor,1))
                OR NOT EXISTS(SELECT FROM andril_social.read_social_matching_evidence(actor,target,1)) THEN
                RAISE EXCEPTION 'Disclosure operation denied' USING ERRCODE='42501';
            END IF;
            sender_epoch:=andril_social.received_like_epoch(actor);
            recipient_epoch:=andril_social.received_like_epoch(target);
            SELECT a.* INTO ack FROM andril_social.social_disclosure_acknowledgements a
                WHERE a.id=acknowledgement AND a.profile_id=actor AND a.module='social'
                    AND a.policy_version=version AND a.module_epoch=sender_epoch;
            IF NOT FOUND OR sender_epoch IS NULL OR recipient_epoch IS NULL THEN
                RAISE EXCEPTION 'Disclosure acknowledgement denied' USING ERRCODE='42501'; END IF;
            SELECT i.* INTO old_interest FROM andril_social.social_directional_interests i
                WHERE i.actor_profile_id=actor AND i.target_profile_id=target FOR UPDATE;
            IF FOUND AND old_interest.is_positive THEN
                RAISE EXCEPTION 'A new affirmative decision is required' USING ERRCODE='22023'; END IF;
            IF EXISTS(SELECT FROM andril_social.social_matches m
                WHERE m.first_profile_id=LEAST(actor,target) AND m.second_profile_id=GREATEST(actor,target)) THEN
                RAISE EXCEPTION 'Disclosure operation denied' USING ERRCODE='42501'; END IF;
            now_utc:=clock_timestamp();
            IF now_utc<ack.acknowledged_at_utc THEN RAISE EXCEPTION 'Disclosure clock unavailable' USING ERRCODE='42501'; END IF;
            INSERT INTO andril_social.social_directional_interests(actor_profile_id,target_profile_id,module,is_positive,recorded_at_utc)
                VALUES(actor,target,'social',true,now_utc)
                ON CONFLICT(actor_profile_id,target_profile_id) DO UPDATE SET is_positive=true,recorded_at_utc=EXCLUDED.recorded_at_utc
                RETURNING decision_revision INTO decision;
            INSERT INTO andril_social.social_interest_disclosures(actor_profile_id,target_profile_id,decision_revision,
                acknowledgement_id,acknowledgement_revision,policy_version,sender_epoch,recipient_epoch,safety_revision,recorded_at_utc)
                VALUES(actor,target,decision,ack.id,ack.revision,version,sender_epoch,recipient_epoch,
                    andril_social.received_like_pair_revision(actor,target),now_utc);
        END;
        $authorize$;

        CREATE FUNCTION andril_social.read_received_likes(actor uuid,before_time timestamptz,before_peer uuid,page_size integer)
        RETURNS TABLE(profile_id uuid,display_name text,liked_at_utc timestamptz)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $read$
        BEGIN
            PERFORM andril_social.social_safety_lock();
            IF andril_social.questionnaire_owner_visible(actor) IS NOT TRUE
                OR NOT EXISTS(SELECT FROM andril_social.read_social_matching_evidence(actor,actor,1)) THEN
                RAISE EXCEPTION 'Received Likes denied' USING ERRCODE='42501'; END IF;
            IF page_size IS NULL OR page_size NOT BETWEEN 1 AND 50 OR (before_time IS NULL)<>(before_peer IS NULL)
                OR (before_time IS NOT NULL AND (NOT isfinite(before_time) OR before_peer='00000000-0000-0000-0000-000000000000'::uuid)) THEN
                RAISE EXCEPTION 'Invalid Received Likes page' USING ERRCODE='22023'; END IF;
            RETURN QUERY SELECT i.actor_profile_id,e.profile_name,i.recorded_at_utc
                FROM andril_social.social_directional_interests i
                JOIN andril_social.social_interest_disclosures d ON d.actor_profile_id=i.actor_profile_id
                    AND d.target_profile_id=i.target_profile_id AND d.decision_revision=i.decision_revision
                    AND d.recorded_at_utc=i.recorded_at_utc AND d.module='social'
                JOIN andril_social.social_disclosure_acknowledgements a ON a.id=d.acknowledgement_id
                    AND a.profile_id=i.actor_profile_id AND a.revision=d.acknowledgement_revision
                    AND a.policy_version=d.policy_version AND a.module_epoch=d.sender_epoch AND a.module='social'
                CROSS JOIN LATERAL andril_social.read_social_matching_evidence(actor,i.actor_profile_id,1) e
                WHERE i.target_profile_id=actor AND i.module='social' AND i.is_positive
                    AND d.policy_version='AND-M5-LEAD-RECEIVED-LIKES-20261129-01'
                    AND d.sender_epoch=andril_social.received_like_epoch(i.actor_profile_id)
                    AND d.recipient_epoch=andril_social.received_like_epoch(actor)
                    AND d.safety_revision=andril_social.received_like_pair_revision(i.actor_profile_id,actor)
                    AND NOT EXISTS(SELECT FROM andril_social.social_pass_history p
                        WHERE p.actor_profile_id=actor AND p.target_profile_id=i.actor_profile_id)
                    AND NOT EXISTS(SELECT FROM andril_social.received_like_legacy_pairs p
                        WHERE p.first_profile_id=LEAST(actor,i.actor_profile_id) AND p.second_profile_id=GREATEST(actor,i.actor_profile_id))
                    AND NOT EXISTS(SELECT FROM andril_social.social_matches m WHERE m.module='social' AND m.state='active'
                        AND m.first_profile_id=LEAST(actor,i.actor_profile_id) AND m.second_profile_id=GREATEST(actor,i.actor_profile_id))
                    AND (before_time IS NULL OR (i.recorded_at_utc,i.actor_profile_id)<(before_time,before_peer))
                ORDER BY i.recorded_at_utc DESC,i.actor_profile_id DESC LIMIT page_size+1;
        END;
        $read$;
        REVOKE ALL ON FUNCTION andril_social.preserve_received_like_evidence(),andril_social.track_interest_disclosure_revision(),
            andril_social.received_like_epoch(uuid),andril_social.received_like_pair_revision(uuid,uuid),
            andril_social.acknowledge_received_like_disclosure(uuid,text,boolean),
            andril_social.authorize_received_like(uuid,uuid,uuid,text),
            andril_social.read_received_likes(uuid,timestamptz,uuid,integer) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        SELECT andril_social.social_safety_lock();
        DO $guard$
        BEGIN
            IF EXISTS(SELECT FROM andril_social.social_disclosure_acknowledgements)
                OR EXISTS(SELECT FROM andril_social.social_interest_disclosures)
                OR EXISTS(SELECT FROM andril_social.social_pass_history)
                OR EXISTS(SELECT FROM andril_social.received_like_legacy_pairs) THEN
                RAISE EXCEPTION 'Preserve disclosure and historical privacy evidence' USING ERRCODE='42501';
            END IF;
        END;
        $guard$;
        DROP FUNCTION andril_social.read_received_likes(uuid,timestamptz,uuid,integer);
        DROP FUNCTION andril_social.authorize_received_like(uuid,uuid,uuid,text);
        DROP FUNCTION andril_social.acknowledge_received_like_disclosure(uuid,text,boolean);
        DROP FUNCTION andril_social.received_like_pair_revision(uuid,uuid);
        DROP FUNCTION andril_social.received_like_epoch(uuid);
        DROP TRIGGER social_interest_disclosure_revision ON andril_social.social_directional_interests;
        DROP FUNCTION andril_social.track_interest_disclosure_revision();
        DROP TABLE andril_social.social_interest_disclosures;
        DROP TABLE andril_social.social_disclosure_acknowledgements;
        DROP TABLE andril_social.social_pass_history;
        DROP TABLE andril_social.received_like_legacy_pairs;
        DROP FUNCTION andril_social.preserve_received_like_evidence();
        ALTER TABLE andril_social.social_directional_interests DROP COLUMN decision_revision;
        """);
}
