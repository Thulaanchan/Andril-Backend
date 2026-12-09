using System.Data;
using Andril.Economy.FlightPoints;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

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
/// Server-authoritative Flight Points grant producer and owner balance/history reader (<c>B05-T20</c>).
/// Awards +5 first-contribution points and +10 First Explorer bonus atomically in one transaction
/// using database-wide partial unique indexes and conflict-safe inserts without reading foreign ledger rows.
/// Completely separate from Learning XP and Economy Coins.
/// </summary>
internal sealed class FlightPointsRewardProducerService(
    IDbContextFactory<HobbiesMapDbContext> contexts,
    IMapSubmissionTransactionAuthorization authorization,
    IFlightPointsLedgerRepository? ledger,
    IGalleryActorContext actors,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly IFlightPointsLedgerRepository? _ledger = ledger;
    private readonly MapContributionRewardEligibilityReader _eligibility = new(contexts, authorization);

    public FlightPointsRewardProducerService(
        IDbContextFactory<HobbiesMapDbContext> contexts,
        IMapSubmissionTransactionAuthorization authorization,
        IGalleryActorContext actors,
        TimeProvider? clock = null)
        : this(contexts, authorization, null, actors, clock)
    {
    }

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

        if (actors.Current is not { IsActive: true, Module: "Hobbies" } refreshed || refreshed.ModuleProfileId != actor.ModuleProfileId)
            return new(FlightPointsGrantOutcome.Denied);

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var owner = await authorization.ResolveActiveHobbiesOwnerAsync(
            db.Database.GetDbConnection(),
            tx.GetDbTransaction(),
            cancellationToken);
        if (owner != actor.ModuleProfileId)
            return new(FlightPointsGrantOutcome.Denied);

        var scope = new MapModerationScope(attractionId, contributionId);
        var evidence = await MapContributionRewardEligibilityReader.QueryEvidence(
            db, scope, actor.ModuleProfileId).SingleOrDefaultAsync(cancellationToken);
        var source = evidence is null
            ? null
            : MapContributionRewardEligibilityReader.VerifyEvidence(
                scope, actor.ModuleProfileId, evidence.Contribution, evidence.Receipt, evidence.Audit, evidence.Media);
        if (source is not { } verified || verified.HobbiesProfileId != actor.ModuleProfileId)
            return new(FlightPointsGrantOutcome.Ineligible);

        var baseEntryId = Guid.NewGuid();
        var explorerEntryId = Guid.NewGuid();
        var baseKey = $"contrib:{verified.ContributionId:N}:first";
        var explorerKey = $"attraction:{verified.AttractionId:N}:first-explorer";
        var now = _clock.GetUtcNow().ToUniversalTime();

        var baseInserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO andril_hobbies.flight_point_ledger(
                ledger_entry_id,
                owner_hobbies_module_profile_id,
                contribution_id,
                attraction_id,
                entry_type,
                reward_type,
                points_delta,
                idempotency_key,
                reversed_entry_id,
                created_at_utc)
            VALUES (
                {baseEntryId},
                {verified.HobbiesProfileId},
                {verified.ContributionId},
                {verified.AttractionId},
                {(int)FlightPointsLedgerEntryType.Grant},
                {(int)FlightPointsRewardType.FirstEligibleContribution},
                {FlightPointsRewardPolicy.FirstEligibleContributionPoints},
                {baseKey},
                NULL,
                {now})
            ON CONFLICT DO NOTHING
            """, cancellationToken);

        if (baseInserted == 0)
        {
            var existingBalance = await new FlightPointsLedgerRepository<HobbiesMapDbContext>(db)
                .GetNetPointsAsync(verified.HobbiesProfileId, cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            return new(FlightPointsGrantOutcome.AlreadyGranted, NetBalance: existingBalance);
        }

        var explorerInserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO andril_hobbies.flight_point_ledger(
                ledger_entry_id,
                owner_hobbies_module_profile_id,
                contribution_id,
                attraction_id,
                entry_type,
                reward_type,
                points_delta,
                idempotency_key,
                reversed_entry_id,
                created_at_utc)
            VALUES (
                {explorerEntryId},
                {verified.HobbiesProfileId},
                {verified.ContributionId},
                {verified.AttractionId},
                {(int)FlightPointsLedgerEntryType.Grant},
                {(int)FlightPointsRewardType.FirstExplorer},
                {FlightPointsRewardPolicy.FirstExplorerBonusPoints},
                {explorerKey},
                NULL,
                {now})
            ON CONFLICT DO NOTHING
            """, cancellationToken);

        // Revalidate actor and eligibility immediately before commit.
        if (actors.Current is not { IsActive: true, Module: "Hobbies" } preCommit
            || preCommit.ModuleProfileId != actor.ModuleProfileId
            || await authorization.ResolveActiveHobbiesOwnerAsync(
                db.Database.GetDbConnection(),
                tx.GetDbTransaction(),
                cancellationToken) != actor.ModuleProfileId)
        {
            await tx.RollbackAsync(cancellationToken);
            return new(FlightPointsGrantOutcome.Denied);
        }

        var netBalance = await new FlightPointsLedgerRepository<HobbiesMapDbContext>(db)
            .GetNetPointsAsync(verified.HobbiesProfileId, cancellationToken);

        await tx.CommitAsync(cancellationToken);

        var awarded = FlightPointsRewardPolicy.FirstEligibleContributionPoints
            + (explorerInserted > 0 ? FlightPointsRewardPolicy.FirstExplorerBonusPoints : 0);

        return new(
            FlightPointsGrantOutcome.Granted,
            PointsAwarded: awarded,
            IncludesFirstExplorerBonus: explorerInserted > 0,
            NetBalance: netBalance);
    }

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
