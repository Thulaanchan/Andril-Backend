using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

// SQL-only, model-neutral explicit SQL eligibility projection for Social matching.
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261202040000_SocialExplicitEligibilityProjection")]
public partial class SocialExplicitEligibilityProjection : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION andril_social.read_social_matching_eligibility(
                caller uuid,
                exact_profile uuid,
                maximum integer)
                RETURNS TABLE(
                    profile_id uuid,
                    is_opted_in boolean,
                    is_active boolean,
                    is_blocked_by_caller boolean,
                    is_caller_blocked_by_candidate boolean)
                LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                SELECT evidence.profile_id,
                    (starter.account_id IS NOT NULL) AS is_opted_in,
                    (lifecycle.state = 'active') AS is_active,
                    EXISTS (
                        SELECT 1 FROM andril_social.social_profile_blocks b
                        WHERE b.blocker_profile_id = caller
                            AND b.blocked_profile_id = evidence.profile_id
                            AND b.module = 'social'
                    ) AS is_blocked_by_caller,
                    EXISTS (
                        SELECT 1 FROM andril_social.social_profile_blocks b
                        WHERE b.blocker_profile_id = evidence.profile_id
                            AND b.blocked_profile_id = caller
                            AND b.module = 'social'
                    ) AS is_caller_blocked_by_candidate
                FROM andril_social.read_social_matching_evidence(caller, exact_profile, maximum) evidence
                JOIN andril_identity.private_module_profiles profile
                    ON profile.id = evidence.profile_id AND profile.module = 'social'
                LEFT JOIN andril_identity.account_starter_memberships starter
                    ON starter.account_id = profile.account_id AND starter.module = 'social'
                LEFT JOIN andril_identity.account_module_lifecycles lifecycle
                    ON lifecycle.account_id = profile.account_id AND lifecycle.module = 'social';
            $$;
            REVOKE ALL ON FUNCTION andril_social.read_social_matching_eligibility(uuid, uuid, integer) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_social.read_social_matching_eligibility(uuid, uuid, integer);
            """);
    }
}
