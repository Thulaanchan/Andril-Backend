using Andril.Groups.Lifecycle;
using Andril.Persistence.DbContexts;

namespace Andril.Persistence.Repositories.Groups;

/// <summary>
/// M4 integration boundary, without a concrete production source. Both methods run
/// on the repository's current PostgreSQL transaction. Resolve the exact canonical
/// Group/conversation mapping and accepted module/message/evaluation/window policy.
/// Acquire a fence shared by ALL qualifying message commit/edit/delete/spam writers,
/// held until outer commit. Revision comparison alone is not a concurrency fence.
/// Never infer a count from last-activity timestamps or the development chat store.
/// Return null/false when unavailable; do not convert missing evidence to zero.
/// </summary>
public interface IGroupMessageActivityAuthority
{
    Task<GroupMessageActivity?> ReadAsync(GroupsDbContext database, GroupLifecycleScope group,
        DateTimeOffset windowStartUtc, DateTimeOffset windowEndUtc, CancellationToken cancellationToken);
    Task<bool> IsCurrentAsync(GroupsDbContext database, GroupMessageActivity evidence, CancellationToken cancellationToken);
}

public sealed class UnavailableGroupMessageActivityAuthority : IGroupMessageActivityAuthority
{
    public Task<GroupMessageActivity?> ReadAsync(GroupsDbContext database, GroupLifecycleScope group,
        DateTimeOffset windowStartUtc, DateTimeOffset windowEndUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<GroupMessageActivity?>(null);
    }
    public Task<bool> IsCurrentAsync(GroupsDbContext database, GroupMessageActivity evidence, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(false);
    }
}
