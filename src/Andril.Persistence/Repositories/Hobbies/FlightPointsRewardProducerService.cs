using System.Data;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Andril.Economy.FlightPoints;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Hobbies;

internal enum FlightPointsGrantOutcome
{
    Granted,
    AlreadyGranted,
    Ineligible,
    Denied,
    Unavailable
}

internal sealed record FlightPointsGrantResult(
    FlightPointsGrantOutcome Outcome,
    int PointsAwarded = 0,
    bool IncludesFirstExplorerBonus = false,
    long? NetBalance = null);

/// <summary>
/// Server-authoritative Flight Points grant producer and owner balance/history reader.
/// Awards +5 first-contribution points and +10 First Explorer bonus strictly from durable
/// approved Map contribution evidence. Completely separate from Learning XP and Economy Coins.
/// </summary>
internal sealed class FlightPointsRewardProducerService(
    IDbContextFactory<HobbiesMapDbContext> contexts,
    IMapSubmissionTransactionAuthorization authorization,
    IGalleryActorContext actors,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<FlightPointsGrantResult> ClaimApprovedContributionRewardAsync(
        Guid attractionId,
        Guid contributionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var actor = actors.Current;
        if (actor is not { IsActive: true, Module: "Hobbies" } || actor.ModuleProfileId == Guid.Empty)
            return new(FlightPointsGrantOutcome.Denied);
        if (attractionId == Guid.Empty || contributionId == Guid.Empty)
            return new(FlightPointsGrantOutcome.Ineligible);

        // Evidence, source deduplication, bonus election and balance are one transaction.
        // A global unique index elects the explorer without reading another owner's ledger.
        if (System.Transactions.Transaction.Current is not null)
            return new(FlightPointsGrantOutcome.Unavailable);

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        if (db.Database.GetDbConnection() is not NpgsqlConnection { State: ConnectionState.Closed } connection
            || db.Database.CurrentTransaction is not null || db.ChangeTracker.HasChanges()
            || db.Database.CreateExecutionStrategy().RetriesOnFailure)
            return new(FlightPointsGrantOutcome.Unavailable);

        var settings = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        if (settings.Enlist || settings.Multiplexing || settings.NoResetOnClose)
            return new(FlightPointsGrantOutcome.Unavailable);

        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken);
        var owner = await authorization.ResolveActiveHobbiesOwnerAsync(
            connection, transaction.GetDbTransaction(), cancellationToken);
        if (owner != actor.ModuleProfileId)
            return new(FlightPointsGrantOutcome.Denied);

        var scope = new MapModerationScope(attractionId, contributionId);
        var evidence = await MapContributionRewardEligibilityReader.QueryEvidence(
            db, scope, actor.ModuleProfileId).SingleOrDefaultAsync(cancellationToken);
        var source = evidence is null ? null : MapContributionRewardEligibilityReader.VerifyEvidence(
            scope, actor.ModuleProfileId, evidence.Contribution, evidence.Receipt, evidence.Audit, evidence.Media);
        if (source is not { } verified)
            return new(FlightPointsGrantOutcome.Ineligible);

        var now = _clock.GetUtcNow();
        var baseGrant = FlightPointsLedgerEntry.CreateGrant(
            Guid.NewGuid(), verified.HobbiesProfileId, verified.ContributionId, verified.AttractionId,
            FlightPointsRewardType.FirstEligibleContribution,
            $"contrib:{verified.ContributionId:N}:first", now);
        var insertedBase = await InsertGrantAsync(db, baseGrant, cancellationToken);
        var insertedBonus = 0;
        if (insertedBase == 1)
        {
            var bonusGrant = FlightPointsLedgerEntry.CreateGrant(
                Guid.NewGuid(), verified.HobbiesProfileId, verified.ContributionId, verified.AttractionId,
                FlightPointsRewardType.FirstExplorer,
                $"attraction:{verified.AttractionId:N}:first-explorer", now);
            insertedBonus = await InsertGrantAsync(db, bonusGrant, cancellationToken);
        }

        // The authority contract holds current owner eligibility through this transaction.
        // Resolve again before release so a changed caller cannot commit either component.
        if (actors.Current is not { IsActive: true, Module: "Hobbies" } refreshed
            || refreshed.ModuleProfileId != actor.ModuleProfileId
            || await authorization.ResolveActiveHobbiesOwnerAsync(
                connection, transaction.GetDbTransaction(), cancellationToken) != actor.ModuleProfileId)
            return new(FlightPointsGrantOutcome.Denied);

        var scopedLedger = new FlightPointsLedgerRepository<HobbiesMapDbContext>(db);
        var balance = await scopedLedger.GetNetPointsAsync(actor.ModuleProfileId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(
            insertedBase == 1 ? FlightPointsGrantOutcome.Granted : FlightPointsGrantOutcome.AlreadyGranted,
            PointsAwarded: insertedBase * FlightPointsRewardPolicy.FirstEligibleContributionPoints
                + insertedBonus * FlightPointsRewardPolicy.FirstExplorerBonusPoints,
            IncludesFirstExplorerBonus: insertedBonus == 1,
            NetBalance: balance);
    }

    private static Task<int> InsertGrantAsync(
        HobbiesMapDbContext db, FlightPointsLedgerEntry entry, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO andril_hobbies.flight_point_ledger
                (ledger_entry_id, owner_hobbies_module_profile_id, contribution_id, attraction_id,
                 entry_type, reward_type, points_delta, idempotency_key, reversed_entry_id, created_at_utc)
            VALUES ({entry.LedgerEntryId}, {entry.OwnerHobbiesModuleProfileId}, {entry.ContributionId},
                {entry.AttractionId}, {(int)entry.EntryType}, {(int)entry.RewardType}, {entry.PointsDelta},
                {entry.IdempotencyKey}, NULL, {entry.CreatedAtUtc})
            ON CONFLICT DO NOTHING
            """, cancellationToken);

    public async Task<long?> ReadBalanceAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var actor = actors.Current;
        if (actor is not { IsActive: true, Module: "Hobbies" } || actor.ModuleProfileId == Guid.Empty)
            return null;
        return await ExecuteScopedReadAsync(
            (_, readLedger, ct) => readLedger.GetNetPointsAsync(actor.ModuleProfileId, ct),
            cancellationToken);
    }

    public async Task<IReadOnlyList<FlightPointsHistoryItem>?> ReadHistoryAsync(
        int offset = 0,
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var actor = actors.Current;
        if (actor is not { IsActive: true, Module: "Hobbies" } || actor.ModuleProfileId == Guid.Empty)
            return null;
        return await ExecuteScopedReadAsync(
            (_, readLedger, ct) => readLedger.GetHistoryAsync(actor.ModuleProfileId, new(offset, limit), ct),
            cancellationToken);
    }

    private async Task<T> ExecuteScopedReadAsync<T>(
        Func<HobbiesMapDbContext, FlightPointsLedgerRepository<HobbiesMapDbContext>, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var scopedLedger = new FlightPointsLedgerRepository<HobbiesMapDbContext>(db);
        var result = await operation(db, scopedLedger, cancellationToken);
        await tx.RollbackAsync(cancellationToken);
        return result;
    }
}
