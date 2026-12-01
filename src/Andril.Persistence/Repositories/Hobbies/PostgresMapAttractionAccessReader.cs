using Andril.Hobbies.Map.Places;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Hobbies;

/// <summary>
/// Canonical PostgreSQL-backed <see cref="IMapContributionAttractionAccessReader"/>.
/// Authorizes contributions only when the attraction exists in <c>andril_hobbies.map_attractions</c>
/// and has an active lifecycle row in <c>andril_hobbies.map_attraction_lifecycle</c>.
/// </summary>
public sealed class PostgresMapAttractionAccessReader(HobbiesMapDbContext db) : IMapContributionAttractionAccessReader
{
    private readonly HobbiesMapDbContext _db = db ?? throw new ArgumentNullException(nameof(db));

    public async Task<bool> IsEligibleForContributionAsync(
        Guid attractionId,
        Guid ownerHobbiesModuleProfileId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (attractionId == Guid.Empty || ownerHobbiesModuleProfileId == Guid.Empty)
        {
            return false;
        }

        return await _db.Set<MapAttraction>()
            .AsNoTracking()
            .Join(
                _db.Set<MapAttractionLifecycleRow>().AsNoTracking().Where(lifecycle => lifecycle.IsActive),
                attraction => attraction.AttractionId,
                lifecycle => lifecycle.AttractionId,
                (attraction, _) => attraction.AttractionId)
            .AnyAsync(id => id == attractionId, cancellationToken);
    }
}
