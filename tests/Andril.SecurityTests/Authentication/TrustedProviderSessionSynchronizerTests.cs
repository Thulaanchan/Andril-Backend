using Andril.API.Authentication;
using Andril.API.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Authentication;

public sealed class TrustedProviderSessionSynchronizerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-08T10:00:00Z");
    private static VerifiedProviderSession Evidence() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now.AddMinutes(10), "provider-current");

    [Fact]
    public async Task RegistrationUsesOnlySourceOwnerExpiryCheckpointAndServerEvent()
    {
        var evidence = Evidence(); var source = new Source(evidence); var store = new Store();
        var result = await Sync(source, store).SynchronizeAsync();
        Assert.Equal(ProviderSessionSyncStatus.Synchronized, result.Status); Assert.Equal(1L, result.Revision);
        var write = Assert.Single(store.Writes);
        Assert.Equal(evidence.Subject, write.Owner.Subject); Assert.Equal(evidence.Account, write.Owner.Account);
        Assert.Equal(evidence.Session, write.Owner.Session); Assert.Equal(evidence.ExpiresAt, write.ExpiresAt);
        Assert.Equal(evidence.Checkpoint, write.Checkpoint); Assert.Equal("register", write.Operation);
        Assert.Equal(0, write.ExpectedRevision); Assert.NotEqual(Guid.Empty, write.EventId);
        Assert.True(store.CheckedBeforeCommit); Assert.True(source.Calls >= 3);
    }

    [Fact]
    public async Task IdenticalSourceHasStableEventIntentAndFreshActiveStateDoesNotWriteAgain()
    {
        var source = new Source(Evidence()); var first = new Store(); var second = new Store();
        await Sync(source, first).SynchronizeAsync(); await Sync(source, second).SynchronizeAsync();
        Assert.Equal(first.Writes[0], second.Writes[0]);
        await Sync(source, first).SynchronizeAsync(); Assert.Single(first.Writes);
    }

    [Theory]
    [InlineData("subject")][InlineData("account")][InlineData("session")][InlineData("expired")]
    [InlineData("infinite")][InlineData("checkpoint")][InlineData("control")][InlineData("long")]
    public async Task InvalidSourceNeverCallsWriter(string change)
    {
        var evidence = Evidence();
        evidence = change switch
        {
            "subject" => evidence with { Subject = Guid.Empty }, "account" => evidence with { Account = Guid.Empty },
            "session" => evidence with { Session = Guid.Empty }, "expired" => evidence with { ExpiresAt = Now },
            "infinite" => evidence with { ExpiresAt = DateTimeOffset.MaxValue },
            "checkpoint" => evidence with { Checkpoint = " " }, "control" => evidence with { Checkpoint = "x\ny" },
            _ => evidence with { Checkpoint = new string('x', 161) }
        };
        var store = new Store();
        Assert.Equal(ProviderSessionSyncStatus.Denied, (await Sync(new Source(evidence), store).SynchronizeAsync()).Status);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task UnavailableProviderNeverInitializesALegacySession()
    {
        var store = new Store();
        Assert.Equal(ProviderSessionSyncStatus.Denied, (await Sync(new Source(null), store).SynchronizeAsync()).Status);
        Assert.Empty(store.Writes);
    }

    [Theory]
    [InlineData(0, false)][InlineData(-1, false)][InlineData(long.MaxValue, false)][InlineData(2, true)]
    public async Task TombstonesAndInvalidRevisionsCannotBeRepairedOrRenewed(long revision, bool terminated)
    {
        var store = new Store { Local = new(revision, Now.AddMinutes(1), terminated) };
        Assert.Equal(ProviderSessionSyncStatus.Denied, (await Sync(new Source(Evidence()), store).SynchronizeAsync()).Status);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task GenuineSourceExtensionRenewsWithObservedRevision()
    {
        var store = new Store { Local = new(4, Now.AddMinutes(1), false) };
        var result = await Sync(new Source(Evidence()), store).SynchronizeAsync();
        Assert.Equal(5L, result.Revision); Assert.Equal("renew", Assert.Single(store.Writes).Operation);
        Assert.Equal(4, store.Writes[0].ExpectedRevision);
    }

    [Fact]
    public async Task ShorterProviderHorizonShortensLocalExpiryWithoutInventingATtl()
    {
        var evidence = Evidence(); var store = new Store { Local = new(4, Now.AddHours(1), false) };
        Assert.Equal(5L, (await Sync(new Source(evidence), store).SynchronizeAsync()).Revision);
        Assert.Equal(evidence.ExpiresAt, Assert.Single(store.Writes).ExpiresAt);
    }

    [Fact]
    public async Task CorruptUnboundedLocalExpiryIsNotInitializedOrRenewed()
    {
        var store = new Store { Local = new(1,null,false) };
        Assert.Equal(ProviderSessionSyncStatus.Denied,(await Sync(new Source(Evidence()),store).SynchronizeAsync()).Status);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task ProviderExpiryIsRoundedDownToPostgresPrecision()
    {
        var evidence=Evidence() with { ExpiresAt=Now.AddMinutes(10).AddTicks(17) };
        var store=new Store();
        Assert.Equal(ProviderSessionSyncStatus.Synchronized,(await Sync(new Source(evidence),store).SynchronizeAsync()).Status);
        var expiry=Assert.Single(store.Writes).ExpiresAt;
        Assert.True(expiry<=evidence.ExpiresAt); Assert.Equal(0,expiry.UtcTicks%10);
    }

    [Fact]
    public async Task ExpiredLocalSessionCannotBeReactivatedByAFreshProviderToken()
    {
        var store=new Store { Local=new(1,Now.AddTicks(-10),false) };
        Assert.Equal(ProviderSessionSyncStatus.Denied,(await Sync(new Source(Evidence()),store).SynchronizeAsync()).Status);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task LocalExpiryDuringWriterAwaitRollsBackRenewal()
    {
        var clock=new AdjustableClock();
        var source=new Source(Evidence()) { OnRead=count=>{if(count==2)clock.Value=Now.AddMinutes(2);} };
        var store=new Store { Local=new(1,Now.AddMinutes(1),false) };
        await Assert.ThrowsAsync<InvalidOperationException>(()=>new TrustedProviderSessionSynchronizer(source,store,clock).SynchronizeAsync());
        Assert.False(store.Committed); Assert.Equal(1,store.Local!.Revision);
    }

    [Theory]
    [InlineData("subject")][InlineData("account")][InlineData("session")][InlineData("expiry")]
    [InlineData("checkpoint")][InlineData("denial")]
    public async Task SourceChangeBeforeCommitRollsBack(string change)
    {
        var evidence = Evidence(); var source = new Source(evidence); var store = new Store();
        source.AfterFirst = change switch
        {
            "subject" => evidence with { Subject = Guid.NewGuid() }, "account" => evidence with { Account = Guid.NewGuid() },
            "session" => evidence with { Session = Guid.NewGuid() }, "expiry" => evidence with { ExpiresAt = Now.AddMinutes(1) },
            "checkpoint" => evidence with { Checkpoint = "changed" }, _ => null
        };
        source.ChangeAfterFirst = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sync(source, store).SynchronizeAsync());
        Assert.Null(store.Local); Assert.False(store.Committed);
    }

    [Fact]
    public async Task HistoricReplayAfterConcurrentRevocationIsNeverReportedActive()
    {
        var store = new Store { TerminateAfterCommit = true };
        var result = await Sync(new Source(Evidence()), store).SynchronizeAsync();
        Assert.Equal(ProviderSessionSyncStatus.Unavailable, result.Status);
    }

    [Fact]
    public async Task ConcurrentRevisionConflictIsNotAutomaticallyRetried()
    {
        var store = new Store { Conflict = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sync(new Source(Evidence()), store).SynchronizeAsync());
        Assert.Single(store.Writes); Assert.False(store.Committed);
    }

    [Fact]
    public async Task CancellationDoesNotWrite()
    {
        var store = new Store(); using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sync(new Source(Evidence()), store).SynchronizeAsync(cts.Token));
        Assert.Empty(store.Writes);
    }

    [Theory]
    [InlineData("Host=remote.example;Database=postgres;Username=reader;SSL Mode=Require")]
    [InlineData("Host=remote.example;Database=postgres;Username=reader;SSL Mode=Disable")]
    [InlineData("Host=localhost;Username=reader")]
    public void UnsafeDatabaseConnectionsAreRejected(string value) =>
        Assert.Throws<InvalidOperationException>(() => PostgresTrustedProviderSessionStore.SafeConnection(value));

    [Fact]
    public void ReaderAndWriterCannotShareLoginOrDatabase()
    {
        Assert.Throws<InvalidOperationException>(() => new PostgresTrustedProviderSessionStore(
            "Host=localhost;Database=postgres;Username=reader", "Host=localhost;Database=postgres;Username=reader"));
        Assert.Throws<InvalidOperationException>(() => new PostgresTrustedProviderSessionStore(
            "Host=localhost;Database=first;Username=reader", "Host=localhost;Database=second;Username=writer"));
        Assert.Throws<InvalidOperationException>(() => new PostgresTrustedProviderSessionStore(
            "Host=pooler.example;Database=postgres;Username=reader.projectA;SSL Mode=VerifyFull",
            "Host=pooler.example;Database=postgres;Username=writer.projectB;SSL Mode=VerifyFull"));
    }

    [Fact]
    public void CompositionIsOffUnlessExplicitlyReviewedAndEnabled()
    {
        var services = new ServiceCollection();
        services.AddTrustedProviderSessionSynchronization(new ConfigurationBuilder().Build());
        Assert.Empty(services);
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public void EnabledCompositionWithoutOwnedRuntimeOrApprovedConnectionsFailsClosed(bool runtime)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["AccountSessions:TrustedRegistration:Enabled"]="true", ["AccountSessions:Enabled"]=runtime.ToString()
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddTrustedProviderSessionSynchronization(config));
    }

    private static TrustedProviderSessionSynchronizer Sync(Source source, Store store) => new(source, store, new Clock());
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class AdjustableClock : TimeProvider { internal DateTimeOffset Value=Now; public override DateTimeOffset GetUtcNow()=>Value; }
    private sealed class Source(VerifiedProviderSession? evidence) : ITrustedProviderSessionSource
    {
        internal int Calls; internal bool ChangeAfterFirst; internal VerifiedProviderSession? AfterFirst;
        internal Action<int>? OnRead;
        public Task<VerifiedProviderSession?> ReadAsync(CancellationToken ct)
        {
            Calls++; OnRead?.Invoke(Calls);
            return Task.FromResult(Calls > 1 && ChangeAfterFirst ? AfterFirst : evidence);
        }
    }
    private sealed class Store : ITrustedProviderSessionStore
    {
        internal LocalProviderSession? Local; internal bool CheckedBeforeCommit, Committed, Conflict, TerminateAfterCommit;
        internal List<ProviderSessionWrite> Writes { get; } = [];
        public Task<LocalProviderSession?> ReadAsync(VerifiedProviderSession source, CancellationToken ct) => Task.FromResult(Local);
        public async Task<long> ApplyAsync(ProviderSessionWrite write, Func<CancellationToken, Task<bool>> recheck, CancellationToken ct)
        {
            Writes.Add(write);
            if (Conflict) throw new InvalidOperationException("Controlled revision conflict");
            CheckedBeforeCommit = true;
            if (!await recheck(ct)) throw new InvalidOperationException("Controlled rollback");
            Committed = true;
            Local = new(write.ExpectedRevision + (TerminateAfterCommit ? 2 : 1), write.ExpiresAt, TerminateAfterCommit);
            return write.ExpectedRevision + 1;
        }
    }
}
