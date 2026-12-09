namespace Andril.API.Authentication;

/// <summary>
/// Reads whether an Andril-owned session record is still active for a confirmed subject and session.
/// Returns <c>null</c> when no owned session row exists yet (e.g. before initial synchronization).
/// </summary>
public interface IOwnedSessionStatusReader
{
    Task<bool?> ReadActiveAsync(Guid subject, Guid session, CancellationToken ct);
}
