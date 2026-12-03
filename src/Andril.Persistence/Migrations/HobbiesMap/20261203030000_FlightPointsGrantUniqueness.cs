using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.HobbiesMap;

/// <summary>
/// Enforces database-wide atomic uniqueness for Flight Points contribution grants and
/// attraction First Explorer bonuses (<c>B05-T20</c>), refusing upgrade if legacy duplicate
/// grants already exist without rewriting financial history.
/// </summary>
public partial class FlightPointsGrantUniqueness : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $$
            BEGIN
                IF EXISTS (
                    SELECT 1 FROM andril_hobbies.flight_point_ledger
                    WHERE entry_type = 1 AND reward_type = 1
                    GROUP BY contribution_id HAVING COUNT(*) > 1
                ) THEN
                    RAISE EXCEPTION 'Legacy duplicate Flight Points contribution grants detected; manual ledger reconciliation required.';
                END IF;

                IF EXISTS (
                    SELECT 1 FROM andril_hobbies.flight_point_ledger
                    WHERE entry_type = 1 AND reward_type = 2
                    GROUP BY attraction_id HAVING COUNT(*) > 1
                ) THEN
                    RAISE EXCEPTION 'Legacy duplicate Flight Points First Explorer grants detected; manual ledger reconciliation required.';
                END IF;
            END $$;

            CREATE UNIQUE INDEX ux_flight_point_ledger_contribution_grant
                ON andril_hobbies.flight_point_ledger(contribution_id)
                WHERE entry_type = 1 AND reward_type = 1;

            CREATE UNIQUE INDEX ux_flight_point_ledger_attraction_first_explorer
                ON andril_hobbies.flight_point_ledger(attraction_id)
                WHERE entry_type = 1 AND reward_type = 2;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP INDEX IF EXISTS andril_hobbies.ux_flight_point_ledger_attraction_first_explorer;
            DROP INDEX IF EXISTS andril_hobbies.ux_flight_point_ledger_contribution_grant;
            """);
    }
}
