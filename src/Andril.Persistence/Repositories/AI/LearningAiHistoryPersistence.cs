using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Persistence;
using Andril.AI.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Learning;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Andril.Persistence.Repositories.AI;

public static class LearningAiHistoryPersistence
{
    public static IAiPrivateHistoryRepository Create(AccountsDbContext accounts, ICurrentUser user,
        IPrivateProfileService profiles, string runtimeRole, TimeProvider? clock = null) =>
        new Reader(new LearningOwnerDocumentTransaction(accounts, user, profiles, runtimeRole, LearningPrivateDocument.AiHistory), clock ?? TimeProvider.System);

    private sealed class Reader(ILearningDocumentBoundary boundary, TimeProvider clock) : IAiPrivateHistoryRepository
    {
        public Task<AiPrivateHistoryResult> ReadAsync(AiAuthorizedActor actor, Guid? conversationId, int limit,
            bool includeMessages, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (actor is not { Module: AiModule.Learning } || actor.UserId == Guid.Empty || actor.ModuleProfileId == Guid.Empty ||
                limit is < 1 or > AiConversationReadPolicy.MaxReadLimit || conversationId == Guid.Empty || includeMessages && conversationId is null)
                return Task.FromResult(new AiPrivateHistoryResult(AiPrivateHistoryOutcome.Denied));
            return boundary.Run(async (ownerDb, owner, ct) =>
            {
                var account = await ownerDb.Database.SqlQueryRaw<string>("SELECT current_setting('andril.account',true) AS \"Value\"").SingleAsync(ct);
                if (!Guid.TryParse(account, out var accountId) || accountId != actor.UserId || owner.Profile != actor.ModuleProfileId)
                    return new AiPrivateHistoryResult(AiPrivateHistoryOutcome.Denied);
                await using var db = new LearningAiDbContext(new DbContextOptionsBuilder<LearningAiDbContext>().UseNpgsql(ownerDb.Database.GetDbConnection()).Options);
                await db.Database.UseTransactionAsync(ownerDb.Database.CurrentTransaction!.GetDbTransaction(), ct);
                var now = clock.GetUtcNow();
                var query = db.Set<AiConversationEntity>().AsNoTracking().Where(c => c.AccountId == actor.UserId &&
                    c.ModuleProfileId == actor.ModuleProfileId && c.Module == AiModule.Learning && c.DeletedAtUtc == null && c.ExpiresAtUtc > now);
                if (conversationId is Guid id) query = query.Where(c => c.Id == id);
                var rows = await query.OrderByDescending(c => c.LastSavedUserMessageAtUtc).ThenBy(c => c.Id).Take(limit).ToListAsync(ct);
                if (conversationId is not null && rows.Count != 1) return new AiPrivateHistoryResult(AiPrivateHistoryOutcome.Denied);
                var projected = rows.Select(c => AiConversationReadPolicy.TryProject(actor, c.Id, c, now)).ToArray();
                if (projected.Any(c => c is null)) return new AiPrivateHistoryResult(AiPrivateHistoryOutcome.Unavailable);
                var summaries = new AiHistoryPage<AiConversationSummary>(projected.Select(c => new AiConversationSummary(
                    c!.ConversationId, c.CreatedAtUtc, c.LastSavedUserMessageAtUtc, c.ExpiresAtUtc)));
                if (!includeMessages) return new AiPrivateHistoryResult(AiPrivateHistoryOutcome.Available, summaries);
                var conversation = rows[0];
                var messages = await db.Set<AiMessageEntity>().AsNoTracking().Where(m => m.AccountId == actor.UserId &&
                    m.ModuleProfileId == actor.ModuleProfileId && m.Module == AiModule.Learning && m.ConversationId == conversation.Id)
                    .OrderByDescending(m => EF.Property<long>(m, "StoreSequence")).Take(limit).ToListAsync(ct);
                messages.Reverse(); var previous = conversation.CreatedAtUtc; var ids = new HashSet<Guid>();
                foreach (var message in messages)
                {
                    var stored = message.ToStoredMessage();
                    if (stored.MessageId == Guid.Empty || !ids.Add(stored.MessageId) || !Enum.IsDefined(stored.Role) ||
                        string.IsNullOrWhiteSpace(stored.Text) || stored.SavedAtUtc.Offset != TimeSpan.Zero ||
                        stored.SavedAtUtc < previous || stored.SavedAtUtc > now || stored.SavedAtUtc >= conversation.ExpiresAtUtc)
                        return new AiPrivateHistoryResult(AiPrivateHistoryOutcome.Unavailable);
                    previous = stored.SavedAtUtc;
                }
                return new AiPrivateHistoryResult(AiPrivateHistoryOutcome.Available, summaries,
                    new AiHistoryPage<AiHistoryMessage>(messages.Select(m => new AiHistoryMessage(m.Id,
                        m.Role == AiStoredMessageRole.User ? "user" : "assistant", m.Text, m.SavedAtUtc))));
            }, failure => new AiPrivateHistoryResult(failure == LearningDocumentFailure.Denied ? AiPrivateHistoryOutcome.Denied : AiPrivateHistoryOutcome.Unavailable), cancellationToken);
        }
    }
}
