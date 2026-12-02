using System.Data;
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
    IFlightPointsLedgerRepository ledger,
    IGalleryActorContext actors,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly MapContributionRewardEligibilityReader _eligibility = new(contexts, authorization);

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

        var source = await _eligibility.FindEligibleSourceAsync(
            new(attractionId, contributionId), cancellationToken);
        if (source is not { } verified || verified.HobbiesProfileId != actor.ModuleProfileId)
            return new(FlightPointsGrantOutcome.Ineligible);

        // Fresh authorization & check whether a grant was already recorded for this approved contribution.
        if (actors.Current is not { IsActive: true, Module: "Hobbies" } refreshed || refreshed.ModuleProfileId != actor.ModuleProfileId)
            return new(FlightPointsGrantOutcome.Denied);

        var grantCheck = await ExecuteScopedReadAsync(async (readDb, readLedger, ct) =>
        {
            var priorContributionGrant = await readDb.FlightPointsLedgerEntries.AsNoTracking()
                .AnyAsync(x => x.OwnerHobbiesModuleProfileId == verified.HobbiesProfileId
                    && x.ContributionId == verified.ContributionId
                    && x.EntryType == FlightPointsLedgerEntryType.Grant, ct);
            if (priorContributionGrant)
            {
                var currentBalance = await readLedger.GetNetPointsAsync(verified.HobbiesProfileId, ct);
                return (PriorGrant: true, ExplorerExists: true, CurrentBalance: currentBalance);
            }

            // First Explorer bonus (+10) applies only if no prior Grant exists on this attraction.
            var attractionHasPriorExplorer = await readDb.FlightPointsLedgerEntries.AsNoTracking()
                .AnyAsync(x => x.AttractionId == verified.AttractionId
                    && x.RewardType == FlightPointsRewardType.FirstExplorer
                    && x.EntryType == FlightPointsLedgerEntryType.Grant, ct);
            return (PriorGrant: false, ExplorerExists: attractionHasPriorExplorer, CurrentBalance: 0L);
        }, cancellationToken);
        if (grantCheck.PriorGrant)
            return new(FlightPointsGrantOutcome.AlreadyGranted, NetBalance: grantCheck.CurrentBalance);

        var attractionHasPriorExplorer = grantCheck.ExplorerExists;

        var now = _clock.GetUtcNow();
        var batch = new List<FlightPointsLedgerEntry>(2)
        {
            FlightPointsLedgerEntry.CreateGrant(
                ledgerEntryId: Guid.NewGuid(),
                ownerHobbiesModuleProfileId: verified.HobbiesProfileId,
                contributionId: verified.ContributionId,
                attractionId: verified.AttractionId,
                rewardType: FlightPointsRewardType.FirstEligibleContribution,
                idempotencyKey: $"contrib:{verified.ContributionId:N}:first",
                createdAt: now)
        };
        var awarded = FlightPointsRewardPolicy.FirstEligibleContributionPoints;
        if (!attractionHasPriorExplorer)
        {
            batch.Add(FlightPointsLedgerEntry.CreateGrant(
                ledgerEntryId: Guid.NewGuid(),
                ownerHobbiesModuleProfileId: verified.HobbiesProfileId,
                contributionId: verified.ContributionId,
                attractionId: verified.AttractionId,
                rewardType: FlightPointsRewardType.FirstExplorer,
                idempotencyKey: $"attraction:{verified.AttractionId:N}:first-explorer",
                createdAt: now));
            awarded += FlightPointsRewardPolicy.FirstExplorerBonusPoints;
        }

        await ledger.AppendAsync(batch, cancellationToken);
        var updatedBalance = await ExecuteScopedReadAsync(
            (_, readLedger, ct) => readLedger.GetNetPointsAsync(verified.HobbiesProfileId, ct),
            cancellationToken);
        return new(
            FlightPointsGrantOutcome.Granted,
            PointsAwarded: awarded,
            IncludesFirstExplorerBonus: !attractionHasPriorExplorer,
            NetBalance: updatedBalance);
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
