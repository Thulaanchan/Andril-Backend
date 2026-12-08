using Andril.API.Authentication;
using Andril.Persistence.Repositories.Economy.Authority;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class TrustedProviderSessionSynchronizationPostgresTests
{
    [LocalPostgresFact]
    public async Task CanonicalSynchronizerPreservesOwnershipAtomicityReplayRevisionAndRevocation()
    {
        await using var f = await FinancialAuthorityDatabase.Create();
        // Mirror the hosted split between the account table owner and the
        // session authority's definer. The lock may see only the scoped account.
        await f.Sql(f.AdminConnection, $"""
            BEGIN;
            GRANT USAGE ON SCHEMA andril_identity TO "{f.ProviderRole}";
            GRANT USAGE, CREATE ON SCHEMA andril_security_authority TO "{f.ProviderRole}";
            GRANT SELECT ON andril_identity.accounts TO "{f.ProviderRole}";
            ALTER FUNCTION andril_security_authority.lock_account(uuid,uuid) OWNER TO "{f.ProviderRole}";
            GRANT EXECUTE ON FUNCTION andril_security_authority.lock_account(uuid,uuid) TO "{f.MigrationRole}";
            REVOKE CREATE ON SCHEMA andril_security_authority FROM "{f.ProviderRole}";
            COMMIT;
            """);
        var source = new Source(new(f.SubjectA,f.AccountA,Guid.NewGuid(),DateTimeOffset.UtcNow.AddMinutes(20),"controlled-provider-source"));
        var unscoped=await Assert.ThrowsAsync<PostgresException>(()=>f.Sql(f.SessionConnection,"""
            SELECT andril_security_authority.apply_session_event(@p0,@p1,@p2,@p3,'register',0,@p4,'fixture','fixture','fixture')
            """,Guid.NewGuid(),f.SubjectA,f.AccountA,source.Value.Session,source.Value.ExpiresAt));
        Assert.Equal("42501",unscoped.SqlState);
        var store = new PostgresTrustedProviderSessionStore(f.ReaderConnection,f.SessionConnection,f.ReaderRole,f.SessionRole);
        var sync = new TrustedProviderSessionSynchronizer(source,store,TimeProvider.System);
        Assert.Equal(1L,(await sync.SynchronizeAsync()).Revision);
        Assert.Equal(1L,(await sync.SynchronizeAsync()).Revision);
        Assert.Equal(1,await f.Scalar("SELECT count(*) FROM andril_security_authority.change_audit WHERE aggregate_id=@p0",source.Value.Session));
        source.Value=source.Value with { ExpiresAt=source.Value.ExpiresAt.AddMinutes(5) };
        Assert.Equal(2L,(await sync.SynchronizeAsync()).Revision);
        Assert.Equal(3,await f.SessionEvent(new(f.SubjectA,f.AccountA,source.Value.Session),"revoke",2));
        Assert.Equal(ProviderSessionSyncStatus.Denied,(await sync.SynchronizeAsync()).Status);

        // A cancelled/changed provider before commit leaves neither row nor audit.
        var rolledBack=Guid.NewGuid(); var rollbackEvent=Guid.NewGuid();
        var write=new ProviderSessionWrite(rollbackEvent,new(f.SubjectA,f.AccountA,rolledBack),"register",0,
            DateTimeOffset.UtcNow.AddMinutes(10),"controlled-rollback");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>store.ApplyAsync(write,_=>Task.FromResult(false),default));
        Assert.Equal(0,await f.Scalar("SELECT count(*) FROM andril_security_authority.sessions WHERE session_id=@p0",rolledBack));
        Assert.Equal(0,await f.Scalar("SELECT count(*) FROM andril_security_authority.change_audit WHERE event_id=@p0",rollbackEvent));

        // Replay is atomic; a different intent under the same key is rejected.
        var replay=write with { EventId=Guid.NewGuid(),Owner=new(f.SubjectA,f.AccountA,Guid.NewGuid()) };
        Assert.Equal(1,await store.ApplyAsync(replay,_=>Task.FromResult(true),default));
        Assert.Equal(1,await store.ApplyAsync(replay,_=>Task.FromResult(true),default));
        var conflict=await Assert.ThrowsAsync<PostgresException>(()=>store.ApplyAsync(replay with { Checkpoint="different" },_=>Task.FromResult(true),default));
        Assert.Equal("40001",conflict.SqlState);
        Assert.Equal(1,await f.Scalar("SELECT count(*) FROM andril_security_authority.change_audit WHERE event_id=@p0",replay.EventId));

        // RLS hides A's session under B's scope; canonical writer still rejects a
        // registration attempt using that hidden foreign session identifier.
        var foreign=source.Value with { Subject=f.SubjectB,Account=f.AccountB };
        Assert.Null(await store.ReadAsync(foreign,default));
        var isolation=await Assert.ThrowsAsync<PostgresException>(()=>new TrustedProviderSessionSynchronizer(
            new Source(foreign),store,TimeProvider.System).SynchronizeAsync());
        Assert.Equal("42501",isolation.SqlState);

        // A reader capability cannot impersonate the writer even if a role
        // label is supplied by a compromised internal composition.
        var readerAsWriter=new PostgresTrustedProviderSessionStore(f.ProviderConnection,f.ReaderConnection,f.ProviderRole,f.ReaderRole);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>readerAsWriter.ApplyAsync(
            write,_=>Task.FromResult(true),default));
    }

    private sealed class Source(VerifiedProviderSession value) : ITrustedProviderSessionSource
    {
        internal VerifiedProviderSession Value=value;
        public Task<VerifiedProviderSession?> ReadAsync(CancellationToken ct)=>Task.FromResult<VerifiedProviderSession?>(Value);
    }
}
