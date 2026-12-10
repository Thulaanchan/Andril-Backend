using Andril.Persistence.DbContexts;
using Andril.Communication.Chat;
using Microsoft.EntityFrameworkCore;

namespace Andril.API.Integrations.Storage;

internal sealed class ChatAttachmentCleanupHostedService(
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    ILogger<ChatAttachmentCleanupHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var storage = scope.ServiceProvider.GetRequiredService<IPrivateChatAttachmentStorage>();
                var db = scope.ServiceProvider.GetRequiredService<MessagingStoreDbContext>();
                await ReconcileBatchAsync(db, storage, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex.GetType().Name + " during private chat attachment cleanup sweep.");
            }

            await Task.Delay(SweepInterval, clock, stoppingToken);
        }
    }

    private async Task ReconcileBatchAsync(
        MessagingStoreDbContext db,
        IPrivateChatAttachmentStorage storage,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        var claims = await db.Database.SqlQuery<CleanupClaim>($"""
            SELECT attachment_id AS "AttachmentId", private_object_key AS "PrivateObjectKey"
            FROM andril_chat.claim_due_chat_attachment_cleanup(50, {now})
            """).ToListAsync(cancellationToken);

        foreach (var claim in claims)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool succeeded;
            try
            {
                succeeded = await storage.DeleteAsync(claim.PrivateObjectKey, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex.GetType().Name + " while deleting an expired private chat attachment.");
                succeeded = false;
            }

            await db.Database.SqlQuery<bool>($"""
                SELECT andril_chat.complete_chat_attachment_cleanup(
                    {claim.AttachmentId}, {succeeded}, {clock.GetUtcNow().ToUniversalTime()}) AS "Value"
                """).SingleAsync(cancellationToken);
        }
    }

    private sealed record CleanupClaim(Guid AttachmentId, string PrivateObjectKey);
}
