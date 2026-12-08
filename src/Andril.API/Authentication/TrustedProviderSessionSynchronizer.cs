using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Andril.Persistence.Repositories.Economy.Authority;

namespace Andril.API.Authentication;

// Candidate trusted service. Intentionally NOT registered, mapped to HTTP, called
// from reads, or composed with production credentials until M2 owner review.
// Input comes exclusively from the verified authentication/source adapter below.
internal sealed record VerifiedProviderSession(Guid Subject, Guid Account, Guid Session,
    DateTimeOffset ExpiresAt, string Checkpoint);
internal sealed record LocalProviderSession(long Revision, DateTimeOffset? ExpiresAt, bool Terminated);
internal sealed record ProviderSessionWrite(Guid EventId, WalletAuthorityRequest Owner, string Operation,
    long ExpectedRevision, DateTimeOffset ExpiresAt, string Checkpoint);

internal interface ITrustedProviderSessionSource
{
    Task<VerifiedProviderSession?> ReadAsync(CancellationToken ct);
}

internal interface ITrustedProviderSessionStore
{
    Task<LocalProviderSession?> ReadAsync(VerifiedProviderSession source, CancellationToken ct);
    // Must recheck inside the writer transaction AFTER the canonical CAS write
    // and BEFORE commit. False/exception/cancellation rolls back write + audit.
    Task<long> ApplyAsync(ProviderSessionWrite write, Func<CancellationToken, Task<bool>> recheck, CancellationToken ct);
}

internal enum ProviderSessionSyncStatus { Synchronized, Denied, Unavailable }
internal sealed record ProviderSessionSyncResult(ProviderSessionSyncStatus Status, long? Revision = null);

internal sealed class TrustedProviderSessionSynchronizer(ITrustedProviderSessionSource source,
    ITrustedProviderSessionStore store, TimeProvider clock)
{
    internal async Task<ProviderSessionSyncResult> SynchronizeAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var observed = await source.ReadAsync(ct);
        if (!Valid(observed)) return new(ProviderSessionSyncStatus.Denied);
        var evidence = Normalize(observed!);
        if (!Valid(evidence)) return new(ProviderSessionSyncStatus.Denied);
        var local = await store.ReadAsync(evidence, ct);
        if (local is { Terminated: true } || local is { Revision: <= 0 } || local is { Revision: long.MaxValue }
            || local is { ExpiresAt: null } || local?.ExpiresAt <= clock.GetUtcNow())
            return new(ProviderSessionSyncStatus.Denied);

        async Task<bool> Recheck(CancellationToken token)
        {
            var current = await source.ReadAsync(token);
            token.ThrowIfCancellationRequested();
            // Keep original immutable intent; a source change requires a new
            // synchronization attempt, never an implicit stale-event retry.
            return (local is null || local.ExpiresAt > clock.GetUtcNow())
                && Valid(current) && Normalize(current!) == evidence;
        }

        if (local?.ExpiresAt is { } until && until == evidence.ExpiresAt)
            return await Recheck(ct)
                ? new(ProviderSessionSyncStatus.Synchronized, local.Revision)
                : new(ProviderSessionSyncStatus.Denied);

        var operation = local is null ? "register" : "renew";
        var expected = local?.Revision ?? 0;
        var intent = string.Join("\n", "ANDRIL_PROVIDER_SESSION_SYNC_V1", evidence.Subject.ToString("D"),
            evidence.Account.ToString("D"), evidence.Session.ToString("D"), operation,
            expected.ToString(CultureInfo.InvariantCulture), evidence.ExpiresAt.ToUniversalTime().ToString("O"), evidence.Checkpoint);
        // Server-derived idempotency key. Caller cannot supply event/operation,
        // revision, expiry, checkpoint, actor, subject or account arguments.
        var eventId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(intent)).AsSpan(0, 16));
        var write = new ProviderSessionWrite(eventId, new(evidence.Subject, evidence.Account, evidence.Session),
            operation, expected, evidence.ExpiresAt.ToUniversalTime(), evidence.Checkpoint);
        var revision = await store.ApplyAsync(write, Recheck, ct);
        // A canonical replay can return an old audit revision after revocation.
        // Never confuse historical replay success with current active standing.
        var after = await store.ReadAsync(evidence, ct);
        if (revision != expected + 1 || after is null || after.Terminated || after.Revision != revision
            || after.ExpiresAt != evidence.ExpiresAt || !await Recheck(ct))
            return new(ProviderSessionSyncStatus.Unavailable);
        return new(ProviderSessionSyncStatus.Synchronized, revision);
    }

    private bool Valid(VerifiedProviderSession? value) => value is not null
        && value.Subject != Guid.Empty && value.Account != Guid.Empty && value.Session != Guid.Empty
        && value.ExpiresAt > clock.GetUtcNow() && value.ExpiresAt != DateTimeOffset.MaxValue
        && !string.IsNullOrWhiteSpace(value.Checkpoint) && value.Checkpoint.Length <= 160
        && !value.Checkpoint.Any(char.IsControl);

    // PostgreSQL timestamptz stores microseconds. Round DOWN so persisted and
    // replayed evidence agrees without ever extending the provider horizon.
    private static VerifiedProviderSession Normalize(VerifiedProviderSession value) => value with
    { ExpiresAt = new DateTimeOffset(value.ExpiresAt.UtcTicks - value.ExpiresAt.UtcTicks % 10, TimeSpan.Zero) };
}
