using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.API.Integrations.RTC;

internal sealed class LiveStreamCleanupHostedService(
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    ILogger<LiveStreamCleanupHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var provider = scope.ServiceProvider.GetRequiredService<LiveKitCallingClient>();
                if (provider.IsConfigured)
                    await ReconcileBatchAsync(scope.ServiceProvider, provider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex.GetType().Name + " during LiveKit stream cleanup sweep.");
            }

            await Task.Delay(SweepInterval, clock, stoppingToken);
        }
    }

    private async Task ReconcileBatchAsync(
        IServiceProvider services,
        LiveKitCallingClient provider,
        CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<MessagingStoreDbContext>();
        var now = clock.GetUtcNow().ToUniversalTime();
        var claims = await db.Database.SqlQuery<CleanupClaim>($"""
            SELECT stream_id AS "StreamId", room_name AS "RoomName", state AS "State"
            FROM andril_chat.claim_due_live_stream_cleanup(50, {now})
            """).ToListAsync(cancellationToken);

        foreach (var claim in claims)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var succeeded = await provider.CloseRoomAsync(claim.RoomName, cancellationToken);
            await db.Database.SqlQuery<bool>($"""
                SELECT andril_chat.complete_live_stream_cleanup(
                    {claim.StreamId}, {succeeded}, {clock.GetUtcNow().ToUniversalTime()}) AS "Value"
                """).SingleAsync(cancellationToken);
        }
    }

    private sealed record CleanupClaim(Guid StreamId, string RoomName, string State);
}
