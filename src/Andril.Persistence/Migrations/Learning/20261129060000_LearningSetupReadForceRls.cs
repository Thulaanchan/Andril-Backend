using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Learning;

[DbContext(typeof(LearningDbContext))]
[Migration("20261129060000_LearningSetupReadForceRls")]
public sealed class LearningSetupReadForceRls:Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("""
        -- The DDL/trigger owner previously bypassed RLS by table ownership. Preserve that
        -- explicit trusted-owner provisioning path, not membership in any runtime role.
        -- Runtime roles are required to be non-owners, NOINHERIT and NOBYPASSRLS.
        CREATE POLICY learning_revision_trusted_owner ON andril_learning.learning_profile_revisions TO CURRENT_USER USING(true) WITH CHECK(true);
        CREATE POLICY learning_selection_trusted_owner ON andril_learning.learning_skill_selections TO CURRENT_USER USING(true) WITH CHECK(true);
        CREATE POLICY learning_goal_trusted_owner ON andril_learning.learning_personal_goals TO CURRENT_USER USING(true) WITH CHECK(true);
        ALTER TABLE andril_learning.learning_profile_revisions FORCE ROW LEVEL SECURITY;
        ALTER TABLE andril_learning.learning_skill_selections FORCE ROW LEVEL SECURITY;
        ALTER TABLE andril_learning.learning_personal_goals FORCE ROW LEVEL SECURITY;
        """);
    protected override void Down(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("""
        ALTER TABLE andril_learning.learning_profile_revisions NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE andril_learning.learning_skill_selections NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE andril_learning.learning_personal_goals NO FORCE ROW LEVEL SECURITY;
        DROP POLICY learning_revision_trusted_owner ON andril_learning.learning_profile_revisions;
        DROP POLICY learning_selection_trusted_owner ON andril_learning.learning_skill_selections;
        DROP POLICY learning_goal_trusted_owner ON andril_learning.learning_personal_goals;
        """);
    protected override void BuildTargetModel(ModelBuilder modelBuilder)=>LearningSnapshotV4.Configure(modelBuilder);
}
