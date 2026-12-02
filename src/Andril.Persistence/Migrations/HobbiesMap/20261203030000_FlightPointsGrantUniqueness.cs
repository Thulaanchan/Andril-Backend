using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.HobbiesMap;

/// <summary>
/// B05-T20: database-wide source deduplication and single First Explorer election.
/// Existing duplicates cause deployment to fail for audited reconciliation; no ledger is rewritten.
/// SQL-only indexes supplement the frozen model used by historical schema characterizations.
/// </summary>
public partial class FlightPointsGrantUniqueness : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE UNIQUE INDEX ux_flight_points_contribution_grant
                ON andril_hobbies.flight_point_ledger (contribution_id, reward_type)
                WHERE entry_type = 1;
            CREATE UNIQUE INDEX ux_flight_points_first_explorer
                ON andril_hobbies.flight_point_ledger (attraction_id)
                WHERE entry_type = 1 AND reward_type = 2;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new System.NotSupportedException("Flight Points grant uniqueness is forward-only; ledger entries require audited reconciliation.");
}
