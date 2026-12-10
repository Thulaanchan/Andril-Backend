using Andril.Hobbies.Map.Places;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Hobbies;

/// <summary>
/// Authoritative opt-in attraction discovery visibility reader backed by map_attraction_lifecycle.
/// Returns Hidden for explicitly deactivated attractions and Visible for active/unrestricted attractions.
/// </summary>
internal sealed class PostgresMapAttractionDiscoveryVisibilityReader(
    IDbContextFactory<HobbiesMapDbContext> contexts) : IMapAttractionDiscoveryVisibilityReader
{
    public async Task<MapAttractionVisibilityBatch> ReadAsync(
        Guid ownerHobbiesModuleProfileId,
        IReadOnlyList<Guid> attractionIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(attractionIds);

        if (ownerHobbiesModuleProfileId == Guid.Empty)
            throw new ArgumentException("A non-empty owner Hobbies profile ID is required.", nameof(ownerHobbiesModuleProfileId));

        if (attractionIds.Count == 0)
            return new MapAttractionVisibilityBatch(ownerHobbiesModuleProfileId, []);

        var requestedIds = attractionIds.Distinct().ToArray();
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var lifecycleRows = await db.Set<MapAttractionLifecycleRow>()
            .AsNoTracking()
            .Where(x => requestedIds.Contains(x.AttractionId))
            .Select(x => new { x.AttractionId, x.IsActive })
            .ToDictionaryAsync(x => x.AttractionId, x => x.IsActive, cancellationToken);

        var decisions = attractionIds.Select(id =>
            lifecycleRows.TryGetValue(id, out var isActive) && !isActive
                ? new MapAttractionVisibilityDecision(id, MapAttractionVisibility.Hidden)
                : new MapAttractionVisibilityDecision(id, MapAttractionVisibility.Visible))
            .ToArray();

        return new MapAttractionVisibilityBatch(ownerHobbiesModuleProfileId, decisions);
    }
}
