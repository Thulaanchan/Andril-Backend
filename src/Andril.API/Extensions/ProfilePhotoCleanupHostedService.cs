using Andril.Common.Accounts.Profiles;
using Andril.Common.DTOs;
using Andril.Common.Entities;
using Andril.Common.Interfaces;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.API.Extensions;

internal interface IProfilePhotoCleanupBatchReconciler
{
    Task<int> ReconcileDueCleanupAsync(int maxCandidates, CancellationToken cancellationToken);
}

internal sealed class ProfilePhotoCleanupBatchReconciler(
    AccountsDbContext db,
    IPrivateProfilePhotoStore store,
    IPrivateProfilePhotoObjectStorage storage,
    IProfileImageInspector inspector,
    IPhotoUploadPolicy policy,
    TimeProvider clock) : IProfilePhotoCleanupBatchReconciler
{
    public async Task<int> ReconcileDueCleanupAsync(int maxCandidates, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!inspector.IsApprovedAndConfigured || !storage.IsConfigured || maxCandidates < 1)
            return 0;

        var cleanupSettings = policy.RequireCleanupSettings();
        var now = clock.GetUtcNow();
        var dueScopes = await db.PrivateProfilePhotos.AsNoTracking()
            .Where(x => x.CleanupPending && !x.IsCurrent
                && (x.State == PhotoState.Failed || (x.State == PhotoState.Stored && x.SupersededAtUtc != null))
                && x.NextCleanupAttemptAtUtc <= now
                && (x.CleanupClaimExpiresAtUtc == null || x.CleanupClaimExpiresAtUtc <= now))
            .OrderBy(x => x.NextCleanupAttemptAtUtc)
            .ThenBy(x => x.Id)
            .Select(x => new { x.ProfileId, x.Module })
            .Distinct()
            .Take(maxCandidates)
            .ToListAsync(cancellationToken);

        var processed = 0;
        foreach (var item in dueScopes)
        {
            var scope = new PhotoScope(item.ProfileId, item.Module);
            while (processed < maxCandidates)
            {
                var claim = await store.ClaimCleanupAsync(scope, cancellationToken);
                if (claim is null)
                    break;

                var outcome = await storage.DeleteAsync(claim.Address, cancellationToken);
                await store.RecordCleanupAsync(
                    claim,
                    outcome is PhotoObjectOutcome.Success or PhotoObjectOutcome.Missing,
                    cleanupSettings.RetryDelay,
                    cancellationToken);
                processed++;
            }
        }

        return processed;
    }
}

internal sealed class ProfilePhotoCleanupHostedService(
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    ILogger<ProfilePhotoCleanupHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var reconciler = scope.ServiceProvider.GetService<IProfilePhotoCleanupBatchReconciler>();
                if (reconciler is not null)
                {
                    await reconciler.ReconcileDueCleanupAsync(PhotoCleanupSettings.ApprovedMaximumCandidates, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex.GetType().Name + " during scheduled profile photo cleanup sweep.");
            }

            await Task.Delay(SweepInterval, clock, stoppingToken);
        }
    }
}
