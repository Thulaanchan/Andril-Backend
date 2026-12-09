using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Groups;

// SQL-only, model-neutral fix for Learning cross-account pending applicant evidence reads under FORCE RLS.
[DbContext(typeof(GroupsDbContext))]
[Migration("20261202040200_FixLearningApplicantProfileEvidence")]
public sealed class FixLearningApplicantProfileEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION andril_groups.read_profile_evidence(actor uuid, source_module text, candidate uuid)
            RETURNS TABLE(age integer, observed_at timestamptz)
            LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
            BEGIN
                IF andril_groups.actor_standing(actor, source_module) IS NOT TRUE THEN RETURN; END IF;
                IF candidate <> actor AND NOT EXISTS (SELECT FROM andril_groups.join_requests r
                    WHERE r.profile_id = candidate AND r.module = source_module AND r.state = 'pending'
                        AND andril_groups.has_capability(actor, source_module, r.group_id, 1)
                        AND andril_groups.can_interact_with_hosts(candidate, source_module, r.group_id)) THEN RETURN; END IF;
                -- For Learning cross-account pending applicants, can_interact_with_hosts already verified
                -- active lifecycle, starter opt-in and age >= 16 under learning_eligibility_read_scopes.
                IF (source_module <> 'learning' OR candidate = actor)
                    AND NOT andril_groups.profile_is_active(candidate, source_module) THEN RETURN; END IF;
                IF andril_groups.profile_is_restricted(candidate, source_module) THEN RETURN; END IF;
                RETURN QUERY SELECT extract(year FROM pg_catalog.age(timezone('UTC', clock_timestamp())::date, d.date_of_birth))::integer, clock_timestamp()
                    FROM andril_identity.private_module_profiles p JOIN andril_identity.account_demographics d ON d.account_id = p.account_id
                    WHERE p.id = candidate AND p.module = source_module;
            END;
            $$;
            REVOKE ALL ON FUNCTION andril_groups.read_profile_evidence(uuid, text, uuid) FROM PUBLIC;
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION andril_groups.read_profile_evidence(actor uuid, source_module text, candidate uuid)
            RETURNS TABLE(age integer, observed_at timestamptz)
            LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
            BEGIN
                IF andril_groups.actor_standing(actor, source_module) IS NOT TRUE THEN RETURN; END IF;
                IF candidate <> actor AND NOT EXISTS (SELECT FROM andril_groups.join_requests r
                    WHERE r.profile_id = candidate AND r.module = source_module AND r.state = 'pending'
                        AND andril_groups.has_capability(actor, source_module, r.group_id, 1)
                        AND andril_groups.can_interact_with_hosts(candidate, source_module, r.group_id)) THEN RETURN; END IF;
                IF NOT andril_groups.profile_is_active(candidate, source_module) OR andril_groups.profile_is_restricted(candidate, source_module) THEN RETURN; END IF;
                RETURN QUERY SELECT extract(year FROM pg_catalog.age(timezone('UTC', clock_timestamp())::date, d.date_of_birth))::integer, clock_timestamp()
                    FROM andril_identity.private_module_profiles p JOIN andril_identity.account_demographics d ON d.account_id = p.account_id
                    WHERE p.id = candidate AND p.module = source_module;
            END;
            $$;
            REVOKE ALL ON FUNCTION andril_groups.read_profile_evidence(uuid, text, uuid) FROM PUBLIC;
            """);
}
