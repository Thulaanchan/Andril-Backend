namespace Andril.API.Authorization.Social;

/// <summary>
/// Executable additive schema candidate, applied only by the disposable PostgreSQL
/// regression until deployment/cleanup is coordinated with M2. Contains no message
/// text, prompt, recommendation, embedding or provider identifier. No runtime grants
/// or automatic migration registration. Access expires with the existing session and
/// module epoch; physical cleanup/retention is not established by this candidate.
/// </summary>
internal static class SocialContextualConversationOwnershipSchema
{
    internal const string CreateSql = """
        CREATE TABLE andril_social_ai.self_context_ownership (
            conversation_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            operation_id uuid NOT NULL UNIQUE DEFAULT gen_random_uuid(),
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

        CREATE FUNCTION andril_social_ai.self_context_actor_current(
            p_subject uuid,p_account uuid,p_profile uuid,p_session uuid,p_epoch uuid)
        RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $fn$
        BEGIN
            IF p_subject IS NULL OR p_account IS NULL OR p_profile IS NULL
                OR p_session IS NULL OR p_epoch IS NULL THEN RETURN false; END IF;
            PERFORM andril_social.social_safety_lock();
            PERFORM pg_advisory_xact_lock_shared(hashtextextended(p_subject::text,0));
            RETURN EXISTS (
                SELECT 1 FROM andril_social_ai.read_social_contextual_actor_state(p_subject) a
                JOIN andril_security_authority.sessions s ON s.account_id=a.account_id
                WHERE a.account_id=p_account AND a.profile_id=p_profile AND a.module_epoch=p_epoch
                    AND a.is_adult AND a.is_opted_in AND a.is_active AND NOT a.is_restricted AND a.is_owner_active
                    AND s.session_id=p_session AND s.revoked_at IS NULL AND s.invalidated_at IS NULL
                    AND s.expires_at IS NOT NULL AND isfinite(s.expires_at) AND s.expires_at>clock_timestamp()
                    AND andril_social_ai.is_current_module_epoch(p_account,p_profile,p_epoch));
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
                    AND c.module_epoch=p_epoch AND c.create_request_id=p_request AND NOT c.closed;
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

        REVOKE ALL ON FUNCTION
            andril_social_ai.self_context_actor_current(uuid,uuid,uuid,uuid,uuid),
            andril_social_ai.create_self_context(uuid,uuid,uuid,uuid,uuid,uuid),
            andril_social_ai.read_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid),
            andril_social_ai.close_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid)
            FROM PUBLIC;
        """;
}
