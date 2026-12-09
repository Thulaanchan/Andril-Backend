using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.SocialRuntime;

// SQL-only, model-neutral Social Contextual AI runtime actor eligibility & module epoch reader.
[DbContext(typeof(SocialRuntimeDbContext))]
[Migration("20261202040300_SocialContextualAiRuntimeAuthority")]
public partial class SocialContextualAiRuntimeAuthority : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_social");

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION andril_social_ai.read_social_contextual_actor_state(subject_id uuid)
                RETURNS TABLE(
                    account_id uuid,
                    profile_id uuid,
                    module_epoch uuid,
                    is_adult boolean,
                    is_opted_in boolean,
                    is_active boolean,
                    is_restricted boolean,
                    is_owner_active boolean)
                LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                SELECT a.id,
                    p.id,
                    e.epoch,
                    (d.date_of_birth <= (timezone('UTC', statement_timestamp())::date - interval '18 years')),
                    (s.account_id IS NOT NULL),
                    (l.state = 'active'),
                    EXISTS (
                        SELECT 1 FROM andril_social.social_profile_restrictions r
                        WHERE r.profile_id = p.id AND r.module = 'social'
                    ),
                    (coalesce(owner.state, 'Active') = 'Active')
                FROM andril_identity.accounts a
                LEFT JOIN andril_identity.account_owner_states owner
                    ON owner.account_id = a.id
                JOIN andril_identity.private_module_profiles p
                    ON p.account_id = a.id AND p.module = 'social' AND p.visibility = 'private'
                JOIN andril_identity.account_demographics d
                    ON d.account_id = a.id
                LEFT JOIN andril_identity.account_starter_memberships s
                    ON s.account_id = a.id AND s.module = 'social'
                LEFT JOIN andril_identity.account_module_lifecycles l
                    ON l.account_id = a.id AND l.module = 'social'
                LEFT JOIN andril_social_ai.module_epochs e
                    ON e.account_id = a.id
                WHERE a.supabase_user_id = subject_id;
            $$;
            REVOKE ALL ON FUNCTION andril_social_ai.read_social_contextual_actor_state(uuid) FROM PUBLIC;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP FUNCTION IF EXISTS andril_social_ai.read_social_contextual_actor_state(uuid);
            """);
    }
}
