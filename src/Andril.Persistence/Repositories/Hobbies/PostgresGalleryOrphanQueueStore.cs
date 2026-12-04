using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Hobbies;

public interface IGalleryOrphanQueueStore
{
    Task<bool> EnqueueOrphanAsync(
        Guid ownerProfileId,
        Guid mediaId,
        string storageObjectKey,
        string reason,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ClaimedGalleryOrphan>> ClaimDueOrphansAsync(
        int maxCandidates,
        Guid claimId,
        CancellationToken cancellationToken = default);

    Task<bool> CompleteOrphanAsync(
        Guid id,
        Guid claimId,
        CancellationToken cancellationToken = default);
}

public sealed record ClaimedGalleryOrphan(Guid Id, string StorageObjectKey);

/// <summary>
/// PostgreSQL durable orphan queue store for Hobbies Gallery private objects (<c>B05-T07</c>).
/// Operates exclusively through <c>SECURITY DEFINER</c> helpers under <c>FORCE ROW LEVEL SECURITY</c>.
/// </summary>
public sealed class PostgresGalleryOrphanQueueStore(
    IDbContextFactory<HobbiesGalleryDbContext> contexts,
    TimeProvider? clock = null) : IGalleryOrphanQueueStore
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<bool> EnqueueOrphanAsync(
        Guid ownerProfileId,
        Guid mediaId,
        string storageObjectKey,
        string reason,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ownerProfileId == Guid.Empty || mediaId == Guid.Empty || string.IsNullOrWhiteSpace(storageObjectKey))
        {
            return false;
        }

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var now = _clock.GetUtcNow().ToUniversalTime();
        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_hobbies.enqueue_gallery_orphan(
                {ownerProfileId},
                {mediaId},
                {storageObjectKey.Trim()},
                {reason},
                {now}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ClaimedGalleryOrphan>> ClaimDueOrphansAsync(
        int maxCandidates,
        Guid claimId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maxCandidates < 1 || claimId == Guid.Empty)
        {
            return [];
        }

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var now = _clock.GetUtcNow().ToUniversalTime();
        return await db.Database.SqlQuery<ClaimedGalleryOrphan>($"""
            SELECT id AS "Id", storage_object_key AS "StorageObjectKey"
            FROM andril_hobbies.claim_due_gallery_orphans({maxCandidates}, {claimId}, {now})
            """).ToListAsync(cancellationToken);
    }

    public async Task<bool> CompleteOrphanAsync(
        Guid id,
        Guid claimId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (id == Guid.Empty || claimId == Guid.Empty)
        {
            return false;
        }

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var now = _clock.GetUtcNow().ToUniversalTime();
        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_hobbies.complete_gallery_orphan({id}, {claimId}, {now}) AS "Value"
            """).SingleAsync(cancellationToken);
    }
}
