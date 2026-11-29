using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Andril.Persistence.Migrations.Learning;

[DbContext(typeof(LearningDbContext))]
[Migration("20261129121000_LearningMutationReceiptsForceRls")]
public sealed class LearningMutationReceiptsForceRls:Migration
{
    protected override void Up(MigrationBuilder b)=>b.Sql("""
        CREATE POLICY learning_receipt_trusted_owner ON andril_learning.learning_mutation_receipts TO CURRENT_USER USING(true) WITH CHECK(true);
        ALTER TABLE andril_learning.learning_mutation_receipts FORCE ROW LEVEL SECURITY;
        """);
    protected override void Down(MigrationBuilder b)=>b.Sql("""
        ALTER TABLE andril_learning.learning_mutation_receipts NO FORCE ROW LEVEL SECURITY;
        DROP POLICY learning_receipt_trusted_owner ON andril_learning.learning_mutation_receipts;
        """);
    protected override void BuildTargetModel(ModelBuilder b)=>LearningSnapshotV4.Configure(b);
}
