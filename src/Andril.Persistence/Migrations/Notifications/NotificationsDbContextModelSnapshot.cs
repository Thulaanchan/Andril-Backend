using System;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

#nullable disable

namespace Andril.Persistence.Migrations.Notifications;

[DbContext(typeof(NotificationsDbContext))]
internal sealed class NotificationsDbContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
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
}
