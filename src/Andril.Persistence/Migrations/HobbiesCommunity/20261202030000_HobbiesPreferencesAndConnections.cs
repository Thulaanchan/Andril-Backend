using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.HobbiesCommunity;

[DbContext(typeof(HobbiesCommunityDbContext))]
[Migration("20261202030000_HobbiesPreferencesAndConnections")]
public sealed class HobbiesPreferencesAndConnections : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "andril_hobbies");

        migrationBuilder.Sql("""
            CREATE TABLE andril_hobbies.hobby_preferences (
                owner_profile_id uuid CONSTRAINT pk_hobby_preferences PRIMARY KEY,
                interests_json jsonb NOT NULL,
                activity_style varchar(100),
                is_discoverable_for_connections boolean NOT NULL,
                revision bigint NOT NULL,
                updated_at_utc timestamp with time zone NOT NULL,
                CONSTRAINT ck_hobby_preferences_profile CHECK (owner_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid),
                CONSTRAINT ck_hobby_preferences_interests_json CHECK (jsonb_typeof(interests_json) = 'array'),
                CONSTRAINT ck_hobby_preferences_revision CHECK (revision > 0)
            );
            REVOKE ALL ON andril_hobbies.hobby_preferences FROM PUBLIC;
            ALTER TABLE andril_hobbies.hobby_preferences ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.hobby_preferences FORCE ROW LEVEL SECURITY;
            CREATE POLICY hobby_preferences_owner ON andril_hobbies.hobby_preferences
                USING (owner_profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid)
                WITH CHECK (owner_profile_id = nullif(current_setting('andril.hobbies_profile', true), '')::uuid);

            CREATE TABLE andril_hobbies.hobby_connections (
                id uuid CONSTRAINT pk_hobby_connections PRIMARY KEY,
                requester_profile_id uuid NOT NULL,
                recipient_profile_id uuid NOT NULL,
                pair_low uuid NOT NULL,
                pair_high uuid NOT NULL,
                status integer NOT NULL,
                revision bigint NOT NULL,
                created_at_utc timestamp with time zone NOT NULL,
                updated_at_utc timestamp with time zone NOT NULL,
                CONSTRAINT ck_hobby_connections_ids CHECK (
                    id <> '00000000-0000-0000-0000-000000000000'::uuid
                    AND requester_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid
                    AND recipient_profile_id <> '00000000-0000-0000-0000-000000000000'::uuid
                    AND requester_profile_id <> recipient_profile_id),
                CONSTRAINT ck_hobby_connections_pair CHECK (pair_low IS NOT NULL AND pair_high IS NOT NULL AND pair_low < pair_high),
                CONSTRAINT ck_hobby_connections_status CHECK (status IN (1, 2, 3, 4, 5)),
                CONSTRAINT ck_hobby_connections_revision CHECK (revision > 0)
            );
            CREATE UNIQUE INDEX ux_hobby_connections_live_pair
                ON andril_hobbies.hobby_connections(pair_low, pair_high)
                WHERE status IN (1, 2);
            REVOKE ALL ON andril_hobbies.hobby_connections FROM PUBLIC;
            ALTER TABLE andril_hobbies.hobby_connections ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_hobbies.hobby_connections FORCE ROW LEVEL SECURITY;
            CREATE POLICY hobby_connections_participant ON andril_hobbies.hobby_connections
                USING (nullif(current_setting('andril.hobbies_profile', true), '')::uuid IN (requester_profile_id, recipient_profile_id))
                WITH CHECK (nullif(current_setting('andril.hobbies_profile', true), '')::uuid IN (requester_profile_id, recipient_profile_id));

            CREATE FUNCTION andril_hobbies.discover_hobby_people(actor uuid, search_query text, max_results integer)
            RETURNS TABLE(profile_id uuid, display_name text, activity_style text, interests_json jsonb)
            LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE bounded integer;
            DECLARE normalized text;
            BEGIN
                IF actor IS NULL
                    OR actor = '00000000-0000-0000-0000-000000000000'::uuid
                    OR nullif(current_setting('andril.hobbies_profile', true), '')::uuid IS DISTINCT FROM actor THEN
                    RETURN;
                END IF;

                IF NOT EXISTS (
                    SELECT 1
                    FROM andril_identity.private_module_profiles ap
                    JOIN andril_identity.account_module_lifecycles al
                        ON al.account_id = ap.account_id AND al.module = 'hobbies'
                    WHERE ap.id = actor
                        AND ap.module = 'hobbies'
                        AND ap.visibility = 'private'
                        AND ap.display_name IS NOT NULL AND length(btrim(ap.display_name)) > 0
                        AND al.state = 'active'
                        AND (to_regprocedure('andril_groups.profile_is_restricted(uuid,text)') IS NULL
                            OR NOT andril_groups.profile_is_restricted(ap.id, 'hobbies'))
                ) THEN
                    RETURN;
                END IF;

                bounded := greatest(1, least(coalesce(max_results, 25), 50));
                normalized := nullif(btrim(coalesce(search_query, '')), '');

                RETURN QUERY
                SELECT p.id, p.display_name::text, hp.activity_style::text, hp.interests_json
                FROM andril_hobbies.hobby_preferences hp
                JOIN andril_identity.private_module_profiles p
                    ON p.id = hp.owner_profile_id AND p.module = 'hobbies'
                JOIN andril_identity.account_module_lifecycles l
                    ON l.account_id = p.account_id AND l.module = 'hobbies'
                WHERE hp.is_discoverable_for_connections = true
                    AND p.id <> actor
                    AND p.visibility = 'private'
                    AND p.display_name IS NOT NULL AND length(btrim(p.display_name)) > 0
                    AND l.state = 'active'
                    AND (to_regprocedure('andril_groups.profile_is_restricted(uuid,text)') IS NULL
                        OR NOT andril_groups.profile_is_restricted(p.id, 'hobbies'))
                    AND (to_regprocedure('andril_groups.pair_is_blocked(uuid,uuid,text)') IS NULL
                        OR NOT andril_groups.pair_is_blocked(actor, p.id, 'hobbies'))
                    AND (normalized IS NULL
                        OR p.display_name ILIKE ('%' || normalized || '%')
                        OR coalesce(hp.activity_style, '') ILIKE ('%' || normalized || '%'))
                ORDER BY p.id
                LIMIT bounded;
            END $$;
            REVOKE ALL ON FUNCTION andril_hobbies.discover_hobby_people(uuid, text, integer) FROM PUBLIC;

            CREATE FUNCTION andril_hobbies.hobby_pair_blocked(actor uuid, peer uuid)
            RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                SELECT CASE
                    WHEN nullif(current_setting('andril.hobbies_profile', true), '')::uuid IS DISTINCT FROM actor THEN false
                    WHEN to_regprocedure('andril_groups.pair_is_blocked(uuid,uuid,text)') IS NULL THEN false
                    ELSE andril_groups.pair_is_blocked(actor, peer, 'hobbies')
                END;
            $$;
            REVOKE ALL ON FUNCTION andril_hobbies.hobby_pair_blocked(uuid, uuid) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION andril_hobbies.hobby_pair_blocked(uuid, uuid);
        DROP FUNCTION andril_hobbies.discover_hobby_people(uuid, text, integer);
        DROP TABLE andril_hobbies.hobby_connections;
        DROP TABLE andril_hobbies.hobby_preferences;
        """);

    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        HobbiesCommunityModelV1.Configure(modelBuilder);
}

[DbContext(typeof(HobbiesCommunityDbContext))]
public sealed class HobbiesCommunitySnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) =>
        HobbiesCommunityModelV1.Configure(modelBuilder);
}
