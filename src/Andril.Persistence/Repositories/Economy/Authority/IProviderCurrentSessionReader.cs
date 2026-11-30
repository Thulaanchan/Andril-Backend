namespace Andril.Persistence.Repositories.Economy.Authority;

// Owner-authoritative, uncached current-session query. Implementations must check
// actual provider invalidation and configured session policy, not merely a JWT or
// a copied local session row. No permissive implementation is registered.
internal interface IProviderCurrentSessionReader
{
    Task<ProviderCurrentSession> ReadAsync(Guid subject, Guid session, CancellationToken token);
}

internal sealed record ProviderCurrentSession(Guid Subject, Guid Session, bool Valid,
    DateTimeOffset? ValidUntil, string Checkpoint);
