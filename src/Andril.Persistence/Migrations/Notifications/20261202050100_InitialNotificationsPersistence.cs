using System;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Notifications;

[DbContext(typeof(NotificationsDbContext))]
[Migration("20261202050100_InitialNotificationsPersistence")]
public partial class InitialNotificationsPersistence : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity("Andril.Persistence.Repositories.Communication.NotificationPersistenceRecord", b =>
        {
            b.Property<DateTimeOffset>("CreatedAtUtc").HasColumnType("timestamp with time zone").HasColumnName("created_at_utc");
            b.Property<Guid>("Id").HasColumnType("uuid").HasColumnName("id");
            b.Property<string>("Module").IsRequired().HasColumnType("character varying(16)").HasColumnName("module");
            b.Property<string>("Preview").HasColumnType("text").HasColumnName("preview");
            b.Property<DateTimeOffset?>("ReadAtUtc").HasColumnType("timestamp with time zone").HasColumnName("read_at_utc");
            b.Property<Guid>("RecipientModuleProfileId").HasColumnType("uuid").HasColumnName("recipient_module_profile_id");
            b.Property<string>("Title").IsRequired().HasColumnType("text").HasColumnName("title");
            b.Property<string>("Type").IsRequired().HasColumnType("text").HasColumnName("type");
            b.HasKey("Id").HasName("pk_notifications");
            b.HasIndex("RecipientModuleProfileId", "Module", "CreatedAtUtc", "Id")
                .HasDatabaseName("ix_notifications_profile_module_created_id");
            b.ToTable("notifications", "andril_notifications");
        });
    }

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(name: "andril_notifications");

        migrationBuilder.CreateTable(
            name: "notifications",
            schema: "andril_notifications",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                recipient_module_profile_id = table.Column<Guid>(type: "uuid", nullable: false),
                module = table.Column<string>(type: "character varying(16)", nullable: false),
                type = table.Column<string>(type: "text", nullable: false),
                title = table.Column<string>(type: "text", nullable: false),
                preview = table.Column<string>(type: "text", nullable: true),
                created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                read_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_notifications", x => x.id);
                table.CheckConstraint("ck_notifications_module", "module IN ('learning', 'hobbies', 'social')");
                table.CheckConstraint("ck_notifications_timestamps", "isfinite(created_at_utc) AND (read_at_utc IS NULL OR isfinite(read_at_utc))");
            });

        migrationBuilder.CreateIndex(
            name: "ix_notifications_profile_module_created_id",
            schema: "andril_notifications",
            table: "notifications",
            columns: new[] { "recipient_module_profile_id", "module", "created_at_utc", "id" });

        migrationBuilder.Sql("""
            REVOKE ALL ON SCHEMA andril_notifications FROM PUBLIC;
            REVOKE ALL ON andril_notifications.notifications FROM PUBLIC;
            ALTER TABLE andril_notifications.notifications ENABLE ROW LEVEL SECURITY;
            ALTER TABLE andril_notifications.notifications FORCE ROW LEVEL SECURITY;

            CREATE POLICY notifications_recipient_owner ON andril_notifications.notifications
                USING (
                    module = nullif(current_setting('andril.module', true), '')
                    AND recipient_module_profile_id = nullif(current_setting('andril.profile', true), '')::uuid
                )
                WITH CHECK (
                    module = nullif(current_setting('andril.module', true), '')
                    AND recipient_module_profile_id = nullif(current_setting('andril.profile', true), '')::uuid
                );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "notifications",
            schema: "andril_notifications");
    }
}
