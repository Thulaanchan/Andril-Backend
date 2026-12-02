using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.LearningCircles;

[DbContext(typeof(LearningCirclesDbContext))]
[Migration("20261202020000_LearningCircleSharedGroups")]
public sealed class LearningCircleSharedGroups : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE andril_learning.circle_authority_scopes (
                id uuid PRIMARY KEY,
                backend_pid integer NOT NULL,
                transaction_id text NOT NULL,
                actor_account uuid NOT NULL,
                actor_subject uuid NOT NULL,
                actor_profile uuid NOT NULL,
                target_account uuid NOT NULL,
                target_profile uuid NOT NULL,
                circle_id uuid NOT NULL,
                purpose integer NOT NULL CHECK (purpose = 6)
            );
            REVOKE ALL ON andril_learning.circle_authority_scopes FROM PUBLIC;
            ALTER TABLE andril_learning.circle_authority_scopes ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_learning.circle_authority_scopes FORCE ROW LEVEL SECURITY;
            CREATE POLICY circle_scope_definer ON andril_learning.circle_authority_scopes
                TO CURRENT_USER USING (true) WITH CHECK (true);

            CREATE POLICY learning_circle_eligibility ON andril_identity.account_module_lifecycles
                FOR SELECT TO CURRENT_USER
                USING (module = 'learning' AND EXISTS (
                    SELECT FROM andril_learning.circle_authority_scopes s
                    WHERE s.backend_pid = pg_backend_pid()
                        AND s.transaction_id = pg_current_xact_id()::text
                        AND s.target_account = account_id
                        AND s.purpose = 6
                        AND s.actor_account = nullif(current_setting('andril.account', true), '')::uuid
                        AND s.actor_subject = nullif(current_setting('andril.subject', true), '')::uuid
                        AND current_setting('andril.module', true) = 'learning'
                        AND EXISTS (
                            SELECT FROM andril_identity.accounts a
                            JOIN andril_identity.private_module_profiles p ON p.account_id = a.id
                            WHERE a.id = s.actor_account AND a.supabase_user_id = s.actor_subject
                                AND p.id = s.actor_profile AND p.module = 'learning'
                        )
                        AND EXISTS (
                            SELECT FROM andril_identity.private_module_profiles p
                            WHERE p.id = s.target_profile AND p.account_id = s.target_account AND p.module = 'learning'
                        )
                ));

            DO $$ DECLARE qualifier text; BEGIN
                SELECT pg_get_expr(polqual, polrelid) INTO STRICT qualifier
                FROM pg_policy
                WHERE polrelid = 'andril_identity.account_module_lifecycles'::regclass
                    AND polname = 'learning_circle_eligibility';
                EXECUTE format(
                    'CREATE POLICY learning_circle_eligibility_lock ON andril_identity.account_module_lifecycles FOR UPDATE TO %I USING (%s) WITH CHECK (false)',
                    current_user, qualifier);
            END $$;

            CREATE FUNCTION andril_learning.circle_shared_group_members(actor uuid, circle_id uuid, terms text, privacy text)
            RETURNS jsonb
            LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE
                caller_account uuid;
                caller_subject uuid;
                member_row record;
                scope_id uuid;
                eligible boolean;
                blocked boolean;
                result jsonb := '[]'::jsonb;
            BEGIN
                IF actor IS NULL OR circle_id IS NULL
                    OR actor = '00000000-0000-0000-0000-000000000000'::uuid
                    OR circle_id = '00000000-0000-0000-0000-000000000000'::uuid
                    OR nullif(terms, '') IS NULL OR nullif(privacy, '') IS NULL
                    OR current_setting('transaction_isolation') <> 'serializable' THEN
                    RETURN NULL;
                END IF;

                IF to_regclass('andril_groups.groups') IS NULL
                    OR to_regclass('andril_groups.memberships') IS NULL THEN
                    RETURN NULL;
                END IF;

                IF NOT pg_try_advisory_xact_lock(hashtextextended('andril.groups.authority', 0)) THEN
                    RAISE EXCEPTION 'Learning circle authority unavailable' USING ERRCODE = 'AG503';
                END IF;

                SELECT a.id, a.supabase_user_id
                INTO caller_account, caller_subject
                FROM andril_identity.accounts a
                JOIN andril_identity.private_module_profiles p ON p.account_id = a.id
                WHERE p.id = actor AND p.module = 'learning'
                    AND a.id = nullif(current_setting('andril.account', true), '')::uuid
                    AND a.supabase_user_id = nullif(current_setting('andril.subject', true), '')::uuid;

                IF NOT FOUND
                    OR NOT andril_learning.scope_visible(actor, 'learning')
                    OR andril_groups.profile_is_restricted(actor, 'learning') THEN
                    RETURN NULL;
                END IF;

                PERFORM 1
                FROM andril_groups.groups g
                JOIN andril_groups.memberships m
                    ON m.group_id = g.id AND m.module = g.module
                WHERE g.id = circle_id
                    AND g.module = 'learning'
                    AND g.kind = 1
                    AND g.is_active
                    AND m.profile_id = actor
                    AND m.departed_at_utc IS NULL
                FOR SHARE OF g, m NOWAIT;

                IF NOT FOUND THEN
                    RETURN NULL;
                END IF;

                -- Check caller eligibility explicitly first
                scope_id := gen_random_uuid();
                INSERT INTO andril_learning.circle_authority_scopes
                VALUES (scope_id, pg_backend_pid(), pg_current_xact_id()::text, caller_account, caller_subject, actor, caller_account, actor, circle_id, 6);

                PERFORM a.id
                FROM andril_identity.accounts a
                JOIN andril_identity.account_starter_memberships sm ON sm.account_id = a.id AND sm.module = 'learning'
                JOIN andril_identity.account_demographics d ON d.account_id = a.id
                JOIN andril_identity.account_module_lifecycles l ON l.account_id = a.id AND l.module = sm.module
                JOIN andril_identity.private_module_profiles p ON p.account_id = a.id AND p.module = sm.module
                WHERE a.id = caller_account AND p.id = actor AND l.state = 'active'
                    AND d.date_of_birth <= timezone('UTC', statement_timestamp())::date - interval '16 years'
                FOR SHARE OF a, sm, d, l, p NOWAIT;
                eligible := FOUND;

                IF eligible THEN
                    PERFORM r.account_id
                    FROM andril_identity.account_policy_records r
                    WHERE r.account_id = caller_account
                        AND ((r.action = 'terms_agreed' AND r.version = terms)
                            OR (r.action = 'privacy_acknowledged' AND r.version = privacy))
                    FOR SHARE NOWAIT;

                    eligible := EXISTS (SELECT FROM andril_identity.account_policy_records r WHERE r.account_id = caller_account AND r.action = 'terms_agreed' AND r.version = terms)
                        AND EXISTS (SELECT FROM andril_identity.account_policy_records r WHERE r.account_id = caller_account AND r.action = 'privacy_acknowledged' AND r.version = privacy);
                END IF;

                DELETE FROM andril_learning.circle_authority_scopes WHERE id = scope_id;
                IF NOT eligible THEN
                    RETURN NULL;
                END IF;

                -- Enumerate and validate active Shared Group co-members.
                -- Any active blocked pair involving the caller fails closed.
                FOR member_row IN
                    SELECT m.profile_id AS profile_id, p.account_id AS account_id
                    FROM andril_groups.memberships m
                    JOIN andril_identity.private_module_profiles p
                        ON p.id = m.profile_id AND p.module = m.module
                    WHERE m.group_id = circle_id
                        AND m.module = 'learning'
                        AND m.departed_at_utc IS NULL
                    ORDER BY m.profile_id
                LOOP
                    IF member_row.profile_id = actor THEN
                        result := result || jsonb_build_array(jsonb_build_object('AccountId', member_row.account_id, 'ProfileId', member_row.profile_id));
                        CONTINUE;
                    END IF;

                    IF andril_groups.pair_is_blocked(actor, member_row.profile_id, 'learning') THEN
                        RETURN NULL;
                    END IF;

                    IF andril_groups.profile_is_restricted(member_row.profile_id, 'learning') THEN
                        CONTINUE;
                    END IF;

                    scope_id := gen_random_uuid();
                    INSERT INTO andril_learning.circle_authority_scopes
                    VALUES (scope_id, pg_backend_pid(), pg_current_xact_id()::text, caller_account, caller_subject, actor, member_row.account_id, member_row.profile_id, circle_id, 6);

                    PERFORM a.id
                    FROM andril_identity.accounts a
                    JOIN andril_identity.account_starter_memberships sm ON sm.account_id = a.id AND sm.module = 'learning'
                    JOIN andril_identity.account_demographics d ON d.account_id = a.id
                    JOIN andril_identity.account_module_lifecycles l ON l.account_id = a.id AND l.module = sm.module
                    JOIN andril_identity.private_module_profiles p ON p.account_id = a.id AND p.module = sm.module
                    WHERE a.id = member_row.account_id AND p.id = member_row.profile_id AND l.state = 'active'
                        AND d.date_of_birth <= timezone('UTC', statement_timestamp())::date - interval '16 years'
                    FOR SHARE OF a, sm, d, l, p NOWAIT;
                    eligible := FOUND;

                    IF eligible THEN
                        PERFORM r.account_id
                        FROM andril_identity.account_policy_records r
                        WHERE r.account_id = member_row.account_id
                            AND ((r.action = 'terms_agreed' AND r.version = terms)
                                OR (r.action = 'privacy_acknowledged' AND r.version = privacy))
                        FOR SHARE NOWAIT;

                        eligible := EXISTS (SELECT FROM andril_identity.account_policy_records r WHERE r.account_id = member_row.account_id AND r.action = 'terms_agreed' AND r.version = terms)
                            AND EXISTS (SELECT FROM andril_identity.account_policy_records r WHERE r.account_id = member_row.account_id AND r.action = 'privacy_acknowledged' AND r.version = privacy);
                    END IF;

                    DELETE FROM andril_learning.circle_authority_scopes WHERE id = scope_id;

                    IF eligible THEN
                        result := result || jsonb_build_array(jsonb_build_object('AccountId', member_row.account_id, 'ProfileId', member_row.profile_id));
                    END IF;
                END LOOP;

                RETURN result;
            EXCEPTION
                WHEN lock_not_available OR serialization_failure OR deadlock_detected THEN
                    RAISE EXCEPTION 'Learning circle authority unavailable' USING ERRCODE = 'AG503';
            END $$;
            REVOKE ALL ON FUNCTION andril_learning.circle_shared_group_members(uuid, uuid, text, text) FROM PUBLIC;

            CREATE FUNCTION andril_learning.circle_row_visible(circle_id uuid, people jsonb, body jsonb)
            RETURNS boolean
            LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE
                actor uuid;
                expected jsonb;
            BEGIN
                IF circle_id IS NULL OR jsonb_typeof(people) <> 'array' OR jsonb_typeof(body) <> 'object' THEN
                    RETURN false;
                END IF;
                IF body->'Members' <> people OR body->>'Id' <> circle_id::text OR body->>'Kind' <> '6' THEN
                    RETURN false;
                END IF;

                SELECT p.id INTO actor
                FROM andril_identity.private_module_profiles p
                WHERE p.account_id = nullif(current_setting('andril.account', true), '')::uuid
                    AND p.module = 'learning'
                    AND andril_learning.scope_visible(p.id, 'learning');

                IF actor IS NULL THEN
                    RETURN false;
                END IF;

                expected := andril_learning.circle_shared_group_members(
                    actor,
                    circle_id,
                    current_setting('andril.peer_terms', true),
                    current_setting('andril.peer_privacy', true));

                RETURN COALESCE(
                    expected IS NOT NULL
                    AND jsonb_array_length(expected) >= 1
                    AND EXISTS (
                        SELECT FROM jsonb_array_elements(expected) e
                        WHERE (e->>'ProfileId')::uuid = actor
                    ),
                    false);
            END $$;
            REVOKE ALL ON FUNCTION andril_learning.circle_row_visible(uuid, jsonb, jsonb) FROM PUBLIC;
            """);

        migrationBuilder.Sql($"""
            CREATE TABLE andril_learning.circle_activities (
                id uuid CONSTRAINT pk_learning_circle_activities PRIMARY KEY,
                module varchar(16) NOT NULL,
                kind integer NOT NULL,
                generation uuid NOT NULL,
                version bigint NOT NULL,
                status varchar(32),
                pair_low uuid,
                pair_high uuid,
                members jsonb NOT NULL,
                content jsonb NOT NULL,
                CONSTRAINT ck_learning_circle_scope CHECK ({LearningCirclesModelV1.Scope}),
                CONSTRAINT ck_learning_circle_members CHECK ({LearningCirclesModelV1.Members})
            );
            REVOKE ALL ON andril_learning.circle_activities FROM PUBLIC;
            ALTER TABLE andril_learning.circle_activities ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_learning.circle_activities FORCE ROW LEVEL SECURITY;
            CREATE POLICY learning_circle_member ON andril_learning.circle_activities
                USING (andril_learning.circle_row_visible(id, members, content))
                WITH CHECK (andril_learning.circle_row_visible(id, members, content));
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE andril_learning.circle_activities;
        DROP FUNCTION andril_learning.circle_row_visible(uuid, jsonb, jsonb);
        DROP FUNCTION andril_learning.circle_shared_group_members(uuid, uuid, text, text);
        DROP POLICY learning_circle_eligibility_lock ON andril_identity.account_module_lifecycles;
        DROP POLICY learning_circle_eligibility ON andril_identity.account_module_lifecycles;
        DROP TABLE andril_learning.circle_authority_scopes;
        """);

    protected override void BuildTargetModel(ModelBuilder modelBuilder) => LearningCirclesModelV1.Configure(modelBuilder);
}

[DbContext(typeof(LearningCirclesDbContext))]
public sealed class LearningCirclesSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) => LearningCirclesModelV1.Configure(modelBuilder);
}
