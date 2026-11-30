using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.DbContexts;

internal static class GroupLifecycleModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<GroupRecord>(entry =>
        {
            entry.Property(row => row.ArchivedAtUtc).HasColumnName("archived_at_utc");
            entry.Property(row => row.RecoveryExpiresAtUtc).HasColumnName("recovery_expires_at_utc");
            entry.Property(row => row.DeletedAtUtc).HasColumnName("deleted_at_utc");
            entry.ToTable("groups", table => table.HasCheckConstraint("ck_groups_lifecycle", """
                (archived_at_utc IS NULL AND recovery_expires_at_utc IS NULL AND deleted_at_utc IS NULL)
                OR (NOT is_active AND archived_at_utc IS NOT NULL AND isfinite(archived_at_utc)
                    AND recovery_expires_at_utc IS NOT NULL AND isfinite(recovery_expires_at_utc)
                    AND recovery_expires_at_utc = archived_at_utc + interval '720 hours'
                    AND (deleted_at_utc IS NULL OR (isfinite(deleted_at_utc) AND deleted_at_utc > recovery_expires_at_utc)))
                """));
        });
        model.Entity<GroupLifecycleReceiptRecord>(entry =>
        {
            entry.ToTable("lifecycle_receipts", table =>
            {
                table.HasCheckConstraint("ck_group_lifecycle_receipt", """
                    request_id <> '00000000-0000-0000-0000-000000000000'::uuid
                    AND evidence_id <> '00000000-0000-0000-0000-000000000000'::uuid
                    AND expected_revision > 0 AND revision > expected_revision AND revision - expected_revision = 1
                    AND operation IN (1,2,3) AND state IN (1,2,3) AND isfinite(recorded_at_utc)
                    AND (activity_evidence_id IS NULL OR activity_evidence_id <> '00000000-0000-0000-0000-000000000000'::uuid)
                    AND (cleanup_receipt_id IS NULL OR cleanup_receipt_id <> '00000000-0000-0000-0000-000000000000'::uuid)
                    """);
            });
            entry.HasKey(row => new { row.GroupId, row.Module, row.RequestId });
            entry.Property(row => row.GroupId).HasColumnName("group_id");
            entry.Property(row => row.Module).HasColumnName("module").HasMaxLength(16);
            entry.Property(row => row.RequestId).HasColumnName("request_id");
            entry.Property(row => row.Operation).HasColumnName("operation");
            entry.Property(row => row.State).HasColumnName("state");
            entry.Property(row => row.ExpectedRevision).HasColumnName("expected_revision");
            entry.Property(row => row.Revision).HasColumnName("revision");
            entry.Property(row => row.EvidenceId).HasColumnName("evidence_id");
            entry.Property(row => row.ActivityEvidenceId).HasColumnName("activity_evidence_id");
            entry.Property(row => row.CleanupReceiptId).HasColumnName("cleanup_receipt_id");
            entry.Property(row => row.RecordedAtUtc).HasColumnName("recorded_at_utc");
            entry.Property(row => row.ArchivedAtUtc).HasColumnName("archived_at_utc");
            entry.Property(row => row.RecoveryExpiresAtUtc).HasColumnName("recovery_expires_at_utc");
            entry.Property(row => row.DeletedAtUtc).HasColumnName("deleted_at_utc");
            entry.HasOne<GroupRecord>().WithMany().HasForeignKey(row => new { row.GroupId, row.Module }).OnDelete(DeleteBehavior.Restrict);
            entry.HasIndex(row => new { row.GroupId, row.Module, row.Revision }).IsUnique();
        });
    }
}

internal sealed class GroupLifecycleReceiptRecord
{
    public Guid GroupId { get; init; }
    public string Module { get; init; } = null!;
    public Guid RequestId { get; init; }
    public int Operation { get; init; }
    public int State { get; init; }
    public long ExpectedRevision { get; init; }
    public long Revision { get; init; }
    public Guid EvidenceId { get; init; }
    public Guid? ActivityEvidenceId { get; init; }
    public Guid? CleanupReceiptId { get; init; }
    public DateTimeOffset RecordedAtUtc { get; init; }
    public DateTimeOffset? ArchivedAtUtc { get; init; }
    public DateTimeOffset? RecoveryExpiresAtUtc { get; init; }
    public DateTimeOffset? DeletedAtUtc { get; init; }
}
