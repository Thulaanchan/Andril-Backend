using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.AI;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class SocialContextualLocalSessionFencePostgresTests
{
    [LocalPostgresFact]
    public async Task LocalSessionFenceBindsOwnedSessionAndBlocksRevocationUntilConsentTransactionEnds()
    {
        await using var fixture = await FinancialAuthorityDatabase.Create();
        var fence = new PostgresSocialConsentLocalSessionFence(new CurrentUser(fixture.SubjectA), () => fixture.SessionA);
        await using var database = new SocialDbContext(
            new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(fixture.ReaderConnection).Options);
        Assert.False(await fence.VerifyAsync(database, fixture.AccountA, fixture.SessionA));

        await using (var transaction = await database.Database.BeginTransactionAsync())
        {
            Assert.False(await fence.VerifyAsync(database, fixture.AccountA, fixture.SessionB));
            Assert.False(await fence.VerifyAsync(database, fixture.AccountB, fixture.SessionA));
            Assert.True(await fence.VerifyAsync(database, fixture.AccountA, fixture.SessionA));
            Assert.Equal(0L, await database.Database.SqlQueryRaw<long>(
                "SELECT count(*) AS \"Value\" FROM andril_security_authority.sessions").SingleAsync());

            // Independently prove that the exact exclusive writer lock cannot be acquired.
            await using var writer = new NpgsqlConnection(fixture.SessionConnection);
            await writer.OpenAsync();
            await using var writerTransaction = await writer.BeginTransactionAsync();
            await using var tryLock = new NpgsqlCommand(
                "SELECT pg_try_advisory_xact_lock(hashtextextended(@subject,0))", writer, writerTransaction);
            tryLock.Parameters.AddWithValue("subject", fixture.SubjectA.ToString("D"));
            Assert.Equal(false, await tryLock.ExecuteScalarAsync());
            await writerTransaction.RollbackAsync();
            await transaction.CommitAsync();
        }

        Assert.Equal(2L, await fixture.SessionEvent(fixture.A, "revoke", 1));
        await using (var transaction = await database.Database.BeginTransactionAsync())
        {
            Assert.False(await fence.VerifyAsync(database, fixture.AccountA, fixture.SessionA));
            await transaction.RollbackAsync();
        }

        // Owner/elevated connections must not qualify as a restricted runtime reader.
        await using var elevated = new SocialDbContext(
            new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(fixture.AdminConnection).Options);
        await using var elevatedTransaction = await elevated.Database.BeginTransactionAsync();
        Assert.False(await fence.VerifyAsync(elevated, fixture.AccountA, fixture.SessionA));
        await elevatedTransaction.RollbackAsync();
    }

    private sealed class CurrentUser(Guid subject) : ICurrentUser
    {
        public Guid? UserId => subject;
        public bool IsAuthenticated => true;
    }
}
