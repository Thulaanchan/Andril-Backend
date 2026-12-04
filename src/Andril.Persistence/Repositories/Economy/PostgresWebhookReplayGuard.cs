using Andril.Economy.Payments;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Andril.Persistence.Repositories.Economy;

/// <summary>
/// Persisted PostgreSQL implementation of <see cref="IWebhookReplayGuard"/> backed by
/// <c>andril_identity.reserve_webhook_replay</c> (and checking <c>andril_economy.payment_events</c>).
/// Replaces volatile process-memory replay maps across restarts and replicas (<c>B04-T18</c>).
/// Uses an independent short-lived connection so it never conflicts with active scoped transactions.
/// </summary>
public sealed class PostgresWebhookReplayGuard(EconomyDbContext db) : IWebhookReplayGuard
{
    public bool TryReserve(
        string provider,
        string eventId,
        string intentHash,
        DateTimeOffset observedAtUtc,
        out WebhookVerificationDecision rejectionReason)
    {
        var (reserved, decision) = TryReserveAsync(provider, eventId, intentHash, observedAtUtc, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        rejectionReason = decision;
        return reserved;
    }

    public async Task<(bool Reserved, WebhookVerificationDecision Decision)> TryReserveAsync(
        string provider,
        string eventId,
        string intentHash,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(intentHash))
            return (false, WebhookVerificationDecision.InvalidHeader);

        var connString = db.Database.GetConnectionString();
        if (string.IsNullOrWhiteSpace(connString))
            return (false, WebhookVerificationDecision.InvalidHeader);

        var normProvider = provider.Trim().ToLowerInvariant();
        var normEventId = eventId.Trim();
        var normHash = intentHash.Trim().ToLowerInvariant();
        var utc = observedAtUtc.ToUniversalTime();

        await using var conn = new NpgsqlConnection(connString);
        await conn.OpenAsync(cancellationToken);

        await using var checkCmd = new NpgsqlCommand(
            "SELECT to_regproc('andril_identity.reserve_webhook_replay') IS NOT NULL",
            conn);
        var hasLedger = await checkCmd.ExecuteScalarAsync(cancellationToken) is true;

        if (hasLedger)
        {
            await using var reserveCmd = new NpgsqlCommand(
                "SELECT andril_identity.reserve_webhook_replay(@p, @e, @h, @t)",
                conn);
            reserveCmd.Parameters.AddWithValue("p", normProvider);
            reserveCmd.Parameters.AddWithValue("e", normEventId);
            reserveCmd.Parameters.AddWithValue("h", normHash);
            reserveCmd.Parameters.AddWithValue("t", utc);
            var outcome = await reserveCmd.ExecuteScalarAsync(cancellationToken) as string;

            return outcome switch
            {
                "Verified" => (true, WebhookVerificationDecision.Verified),
                "DuplicateReplay" => (false, WebhookVerificationDecision.DuplicateReplay),
                "PayloadMismatch" => (false, WebhookVerificationDecision.PayloadMismatch),
                _ => (false, WebhookVerificationDecision.InvalidHeader)
            };
        }

        await using var eventCmd = new NpgsqlCommand(
            "SELECT intent FROM andril_economy.payment_events WHERE provider = @p AND event_id = @e LIMIT 1",
            conn);
        eventCmd.Parameters.AddWithValue("p", normProvider);
        eventCmd.Parameters.AddWithValue("e", normEventId);
        var existingIntent = await eventCmd.ExecuteScalarAsync(cancellationToken) as string;

        if (existingIntent is null)
            return (true, WebhookVerificationDecision.Verified);

        return string.Equals(existingIntent, normHash, StringComparison.OrdinalIgnoreCase)
            ? (false, WebhookVerificationDecision.DuplicateReplay)
            : (false, WebhookVerificationDecision.PayloadMismatch);
    }
}
