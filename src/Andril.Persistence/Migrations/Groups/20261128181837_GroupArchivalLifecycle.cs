using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Groups
{
    /// <inheritdoc />
    public partial class GroupArchivalLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "archived_at_utc",
                schema: "andril_groups",
                table: "groups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "deleted_at_utc",
                schema: "andril_groups",
                table: "groups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "recovery_expires_at_utc",
                schema: "andril_groups",
                table: "groups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "lifecycle_receipts",
                schema: "andril_groups",
                columns: table => new
                {
                    group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    module = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    operation = table.Column<int>(type: "integer", nullable: false),
                    state = table.Column<int>(type: "integer", nullable: false),
                    expected_revision = table.Column<long>(type: "bigint", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    evidence_id = table.Column<Guid>(type: "uuid", nullable: false),
                    activity_evidence_id = table.Column<Guid>(type: "uuid", nullable: true),
                    cleanup_receipt_id = table.Column<Guid>(type: "uuid", nullable: true),
                    recorded_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    archived_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    recovery_expires_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    deleted_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_lifecycle_receipts", x => new { x.group_id, x.module, x.request_id });
                    table.CheckConstraint("ck_group_lifecycle_receipt", "request_id <> '00000000-0000-0000-0000-000000000000'::uuid\nAND evidence_id <> '00000000-0000-0000-0000-000000000000'::uuid\nAND expected_revision > 0 AND revision > expected_revision AND revision - expected_revision = 1\nAND operation IN (1,2,3) AND state IN (1,2,3) AND isfinite(recorded_at_utc)\nAND (activity_evidence_id IS NULL OR activity_evidence_id <> '00000000-0000-0000-0000-000000000000'::uuid)\nAND (cleanup_receipt_id IS NULL OR cleanup_receipt_id <> '00000000-0000-0000-0000-000000000000'::uuid)");
                    table.ForeignKey(
                        name: "FK_lifecycle_receipts_groups_group_id_module",
                        columns: x => new { x.group_id, x.module },
                        principalSchema: "andril_groups",
                        principalTable: "groups",
                        principalColumns: new[] { "id", "module" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_groups_lifecycle",
                schema: "andril_groups",
                table: "groups",
                sql: "(archived_at_utc IS NULL AND recovery_expires_at_utc IS NULL AND deleted_at_utc IS NULL)\nOR (NOT is_active AND archived_at_utc IS NOT NULL AND isfinite(archived_at_utc)\n    AND recovery_expires_at_utc IS NOT NULL AND isfinite(recovery_expires_at_utc)\n    AND recovery_expires_at_utc = archived_at_utc + interval '720 hours'\n    AND (deleted_at_utc IS NULL OR (isfinite(deleted_at_utc) AND deleted_at_utc > recovery_expires_at_utc)))");

            migrationBuilder.CreateIndex(
                name: "IX_lifecycle_receipts_group_id_module_revision",
                schema: "andril_groups",
                table: "lifecycle_receipts",
                columns: new[] { "group_id", "module", "revision" },
                unique: true);
            migrationBuilder.Sql("""
                REVOKE ALL ON andril_groups.lifecycle_receipts FROM PUBLIC;
                ALTER TABLE andril_groups.lifecycle_receipts ENABLE ROW LEVEL SECURITY;
                ALTER TABLE andril_groups.lifecycle_receipts FORCE ROW LEVEL SECURITY;
                CREATE POLICY groups_authority ON andril_groups.lifecycle_receipts TO CURRENT_USER USING (true) WITH CHECK (true);
                
                CREATE FUNCTION andril_groups.protect_lifecycle_receipts() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog AS $$
                BEGIN
                    RAISE EXCEPTION 'Group lifecycle receipts are immutable' USING ERRCODE = '42501';
                END;
                $$;
                REVOKE ALL ON FUNCTION andril_groups.protect_lifecycle_receipts() FROM PUBLIC;
                CREATE TRIGGER protect_lifecycle_receipts BEFORE UPDATE OR DELETE ON andril_groups.lifecycle_receipts
                FOR EACH ROW EXECUTE FUNCTION andril_groups.protect_lifecycle_receipts();
                
                CREATE FUNCTION andril_groups.protect_lifecycle_transition() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog AS $$
                BEGIN
                    IF OLD.deleted_at_utc IS NOT NULL AND NEW IS DISTINCT FROM OLD THEN
                        RAISE EXCEPTION 'Deleted Group is terminal' USING ERRCODE = '23514';
                    END IF;
                    IF (NEW.is_active, NEW.archived_at_utc, NEW.recovery_expires_at_utc, NEW.deleted_at_utc)
                       IS DISTINCT FROM (OLD.is_active, OLD.archived_at_utc, OLD.recovery_expires_at_utc, OLD.deleted_at_utc)
                       AND (NEW.archived_at_utc IS NOT NULL OR OLD.archived_at_utc IS NOT NULL) THEN
                        IF OLD.revision = 9223372036854775807 OR NEW.revision - 1 <> OLD.revision THEN
                            RAISE EXCEPTION 'Lifecycle revision conflict' USING ERRCODE = '23514';
                        END IF;
                        IF OLD.archived_at_utc IS NOT NULL AND NEW.archived_at_utc IS NOT NULL
                           AND (NEW.archived_at_utc, NEW.recovery_expires_at_utc) IS DISTINCT FROM (OLD.archived_at_utc, OLD.recovery_expires_at_utc) THEN
                            RAISE EXCEPTION 'Recovery window is immutable' USING ERRCODE = '23514';
                        END IF;
                        IF NEW.deleted_at_utc IS NOT NULL AND OLD.archived_at_utc IS NULL THEN
                            RAISE EXCEPTION 'Deletion requires archived Group' USING ERRCODE = '23514';
                        END IF;
                    END IF;
                    RETURN NEW;
                END;
                $$;
                REVOKE ALL ON FUNCTION andril_groups.protect_lifecycle_transition() FROM PUBLIC;
                CREATE TRIGGER protect_lifecycle_transition BEFORE UPDATE ON andril_groups.groups
                FOR EACH ROW EXECUTE FUNCTION andril_groups.protect_lifecycle_transition();
                """ );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT FROM andril_groups.lifecycle_receipts)
                       OR EXISTS (SELECT FROM andril_groups.groups WHERE archived_at_utc IS NOT NULL OR deleted_at_utc IS NOT NULL) THEN
                        RAISE EXCEPTION 'Cannot discard retained Group lifecycle evidence' USING ERRCODE = '23514';
                    END IF;
                END $$;
                DROP TRIGGER protect_lifecycle_transition ON andril_groups.groups;
                DROP FUNCTION andril_groups.protect_lifecycle_transition();
                DROP TRIGGER protect_lifecycle_receipts ON andril_groups.lifecycle_receipts;
                DROP FUNCTION andril_groups.protect_lifecycle_receipts();
                """ );
            migrationBuilder.DropTable(
                name: "lifecycle_receipts",
                schema: "andril_groups");

            migrationBuilder.DropCheckConstraint(
                name: "ck_groups_lifecycle",
                schema: "andril_groups",
                table: "groups");

            migrationBuilder.DropColumn(
                name: "archived_at_utc",
                schema: "andril_groups",
                table: "groups");

            migrationBuilder.DropColumn(
                name: "deleted_at_utc",
                schema: "andril_groups",
                table: "groups");

            migrationBuilder.DropColumn(
                name: "recovery_expires_at_utc",
                schema: "andril_groups",
                table: "groups");
        }
    }
}
