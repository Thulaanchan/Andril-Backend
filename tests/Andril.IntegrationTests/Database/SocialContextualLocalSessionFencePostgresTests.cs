using System.Security.Claims;
using Andril.API.Authorization.Social;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.Repositories.Economy.Authority;
using Microsoft.AspNetCore.Http;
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

    [LocalPostgresFact]
    public async Task ProviderAndLocalSessionAuthoritiesAreBothRequiredAndBoundToSameActor()
    {
        await using var fixture = await FinancialAuthorityDatabase.Create();
        var currentUser = new CurrentUser(fixture.SubjectA);
        var context = new DefaultHttpContext();
        var accessor = new HttpContextAccessor { HttpContext = context };
        void Bind(Guid session, bool expired = false) => context.User = new ClaimsPrincipal(
            new ClaimsIdentity(new[]
            {
                new Claim("sub", fixture.SubjectA.ToString("D")),
                new Claim("session_id", session.ToString("D")),
                new Claim("exp", DateTimeOffset.UtcNow.AddMinutes(expired ? -5 : 5)
                    .ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture))
            }, "fixture"));
        Bind(fixture.SessionA);

        // The provider response is a controlled test observation. The local registry
        // and transaction fence are real restricted PostgreSQL, not mocked.
        var provider = new ProviderFixture(new ProviderCurrentSession(
            fixture.SubjectA, fixture.SessionA, true, DateTimeOffset.UtcNow.AddMinutes(3), "fixture-checkpoint"));
        var identity = new ConfirmedIdentity(fixture.SubjectA);
        var authority = new SocialContextualSessionAuthority(currentUser, identity, accessor, TimeProvider.System, provider);
        await using var db = new SocialDbContext(
            new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(fixture.ReaderConnection).Options);
        Assert.False(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
        Assert.Equal(0, provider.Calls);

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.False(await new SocialContextualSessionAuthority(currentUser, identity, accessor,
                TimeProvider.System, null).VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            Assert.False(await authority.VerifyAsync(db, fixture.AccountB, fixture.SessionA));
            Bind(fixture.SessionA, expired: true);
            Assert.False(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            Bind(fixture.SessionB);
            Assert.False(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            Assert.Equal(0, provider.Calls);
            Bind(fixture.SessionA);
            Assert.True(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            Assert.Equal(1, provider.Calls);

            var valid = provider.Observation;
            provider.Observation = valid with { Valid = false };
            Assert.False(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            provider.Observation = valid with { Subject = fixture.SubjectB };
            Assert.False(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            provider.Observation = valid with { Session = fixture.SessionB };
            Assert.False(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            provider.Observation = valid with { ValidUntil = DateTimeOffset.UtcNow.AddMinutes(-1) };
            Assert.False(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            provider.Observation = valid with { Checkpoint = "" };
            Assert.False(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            provider.Observation = valid;
            provider.Unavailable = true;
            Assert.False(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            provider.Unavailable = false;
            provider.AfterRead = () => Bind(fixture.SessionB);
            Assert.False(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            provider.AfterRead = null;
            Bind(fixture.SessionA);
            Assert.True(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
            await tx.CommitAsync();
        }

        Assert.Equal(2L, await fixture.SessionEvent(fixture.A, "revoke", 1));
        await using var revoked = await db.Database.BeginTransactionAsync();
        var calls = provider.Calls;
        Assert.False(await authority.VerifyAsync(db, fixture.AccountA, fixture.SessionA));
        Assert.Equal(calls, provider.Calls);
        await revoked.RollbackAsync();
        await SocialContextualConversationOwnershipPostgresChecks.RunAsync();
    }

    private sealed class ConfirmedIdentity(Guid subject) : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid candidate) => candidate == subject;
    }

    private sealed class ProviderFixture(ProviderCurrentSession observation) : IProviderCurrentSessionReader
    {
        public ProviderCurrentSession Observation { get; set; } = observation;
        public bool Unavailable { get; set; }
        public Action? AfterRead { get; set; }
        public int Calls { get; private set; }

        public Task<ProviderCurrentSession> ReadAsync(Guid subject, Guid session, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            if (Unavailable) throw new InvalidOperationException("Fixture unavailable");
            AfterRead?.Invoke();
            return Task.FromResult(Observation);
        }
    }

    private sealed class CurrentUser(Guid subject) : ICurrentUser
    {
        public Guid? UserId => subject;
        public bool IsAuthenticated => true;
    }
}
