using System.Data;
using Andril.Persistence.Repositories.Economy.Authority;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Andril.IntegrationTests.Database;

public sealed partial class FinancialAuthorityPostgresTests
{
    private readonly ITestOutputHelper output;
    public FinancialAuthorityPostgresTests(ITestOutputHelper output)=>this.output=output;
    [LocalPostgresFact]
    public async Task MigrationChainsRestrictedRolesAndOwnedReadsPreserveExistingAssets()
    {
        await using var f=await FinancialAuthorityDatabase.Create();
        var before=await f.WalletFingerprint();
        await using(var migration=f.Authority())
        {
            Assert.Equal(4,(await migration.Database.GetAppliedMigrationsAsync()).Count());
            Assert.False(migration.Database.HasPendingModelChanges());
        }
        await using var connection=new NpgsqlConnection(f.ReaderConnection); await connection.OpenAsync();
        await using(var flags=new NpgsqlCommand("SELECT rolsuper,rolbypassrls,rolcreatedb,rolcreaterole FROM pg_roles WHERE rolname=current_user",connection))
        await using(var reader=await flags.ExecuteReaderAsync())
        { Assert.True(await reader.ReadAsync()); for(var i=0;i<4;i++) Assert.False(reader.GetBoolean(i)); }
        await using(var unscoped=new NpgsqlCommand("SELECT count(*) FROM andril_security_authority.sessions",connection))
            Assert.Equal(0L,await unscoped.ExecuteScalarAsync());
        await using(var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var rows=await PostgresAuthorityRegistry.ReadAsync(connection,transaction,f.A,true);
            Assert.Equal(WalletAuthorityPrerequisiteResult.Satisfied,WalletAuthorityPrerequisites.Check(f.A,rows.Session,rows.Account,DateTimeOffset.UtcNow));
            await using var visible=new NpgsqlCommand("SELECT count(*) FROM andril_economy.coin_wallets",connection,transaction);
            Assert.Equal(1L,await visible.ExecuteScalarAsync());
            await using var foreign=new NpgsqlCommand("SELECT count(*) FROM andril_economy.coin_wallets WHERE account_id=@id",connection,transaction);
            foreign.Parameters.AddWithValue("id",f.AccountB); Assert.Equal(0L,await foreign.ExecuteScalarAsync());
            await transaction.CommitAsync();
        }
        await using(var reset=new NpgsqlCommand("SELECT count(*) FROM andril_security_authority.sessions",connection))
            Assert.Equal(0L,await reset.ExecuteScalarAsync());
        Assert.Equal(3,await f.Scalar("SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='andril_security_authority' AND c.relkind='r' AND c.relrowsecurity AND c.relforcerowsecurity"));
        Assert.Equal(before,await f.WalletFingerprint());
        output.WriteLine("Restricted runtime: no SUPERUSER/BYPASSRLS/CREATEDB/CREATEROLE; owned read passed; foreign and unscoped rows denied; assets unchanged.");
    }

    [LocalPostgresFact]
    public async Task WritersRequireSeparateCapabilitiesAndKeepAuditAtomic()
    {
        await using var f=await FinancialAuthorityDatabase.Create(); var before=await f.WalletFingerprint();
        foreach(var roleConnection in new[]{f.ReaderConnection,f.SessionConnection,f.EligibilityConnection})
        {
            var denied=await Assert.ThrowsAsync<PostgresException>(()=>f.Sql(roleConnection,
                "UPDATE andril_security_authority.wallet_read_eligibility SET wallet_read_allowed=true"));
            Assert.Equal("42501",denied.SqlState);
        }
        foreach(var roleConnection in new[]{f.ReaderConnection,f.SessionConnection})
        {
            await using var connection=new NpgsqlConnection(roleConnection); await connection.OpenAsync();
            await using var tx=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var denied=await Assert.ThrowsAsync<PostgresException>(()=>PostgresAuthorityRegistry.ApplyEligibilityAsync(connection,tx,
                Guid.NewGuid(),f.SubjectA,f.AccountA,true,1,"unauthorized-test","test"));
            Assert.Equal("42501",denied.SqlState);
        }
        var eventId=Guid.NewGuid();
        Assert.Equal(2,await f.Eligibility(f.A,false,1,eventId));
        Assert.Equal(2,await f.Eligibility(f.A,false,1,eventId));
        Assert.Equal(1,await f.Scalar("SELECT count(*) FROM andril_security_authority.change_audit WHERE event_id=@p0",eventId));
        Assert.Equal("40001",(await Assert.ThrowsAsync<PostgresException>(()=>f.Eligibility(f.A,true,1))).SqlState);
        await using(var connection=new NpgsqlConnection(f.EligibilityConnection))
        {
            await connection.OpenAsync(); await using var tx=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await PostgresAuthorityRegistry.ApplyEligibilityAsync(connection,tx,Guid.NewGuid(),f.SubjectA,f.AccountA,true,2,"test-m6","test");
            await tx.RollbackAsync();
        }
        Assert.Equal(2,await f.Scalar("SELECT revision FROM andril_security_authority.wallet_read_eligibility WHERE account_id=@p0",f.AccountA));
        Assert.Equal(0,await f.Scalar("SELECT count(*) FROM andril_security_authority.wallet_read_eligibility WHERE account_id=@p0 AND wallet_read_allowed",f.AccountA));
        Assert.Equal(before,await f.WalletFingerprint());
    }

    [LocalPostgresFact]
    public async Task DelayedDuplicatedAndOutOfOrderSessionEventsNeverResurrectRevocation()
    {
        await using var f=await FinancialAuthorityDatabase.Create(); var before=await f.WalletFingerprint();
        var revoke=Guid.NewGuid();
        Assert.Equal(2,await f.SessionEvent(f.A,"revoke",1,revoke));
        Assert.Equal(2,await f.SessionEvent(f.A,"revoke",1,revoke));
        Assert.Equal("40001",(await Assert.ThrowsAsync<PostgresException>(()=>f.SessionEvent(f.A,"renew",1))).SqlState);
        Assert.Equal("42501",(await Assert.ThrowsAsync<PostgresException>(()=>f.SessionEvent(f.A,"renew",2))).SqlState);
        var extra=f.A with {Session=Guid.NewGuid()};var registration=Guid.NewGuid();
        Assert.Equal(1,await f.SessionEvent(extra,"register",0,registration));
        Assert.Equal(2,await f.SessionEvent(extra,"revoke",1));
        Assert.Equal(1,await f.SessionEvent(extra,"register",0,registration));
        Assert.Equal(1,await f.Scalar("SELECT count(*) FROM andril_security_authority.sessions WHERE session_id=@p0 AND revision=2 AND revoked_at IS NOT NULL",extra.Session));
        var unknown=f.A with {Session=Guid.NewGuid()};
        Assert.Equal(1,await f.SessionEvent(unknown,"invalidate",0));
        Assert.Equal("42501",(await Assert.ThrowsAsync<PostgresException>(()=>f.SessionEvent(unknown,"register",1))).SqlState);
        Assert.Equal("42501",(await Assert.ThrowsAsync<PostgresException>(()=>f.SessionEvent(f.B with {Session=f.SessionA},"renew",2))).SqlState);
        Assert.Equal(1,await f.Scalar("SELECT count(*) FROM andril_security_authority.change_audit WHERE event_id=@p0",revoke));
        Assert.Equal(before,await f.WalletFingerprint());
    }

    [LocalPostgresFact]
    public async Task MigrationDowngradeRetainsAuditedDataAndEmptyChainCanRoundTrip()
    {
        await using(var f=await FinancialAuthorityDatabase.Create())
        {
            var before=await f.WalletFingerprint();await using var context=f.Authority();
            await Assert.ThrowsAsync<PostgresException>(()=>context.GetService<IMigrator>().MigrateAsync("0"));
            // The additive read policy can be removed before the older
            // retained-data guard stops the remaining downgrade.
            Assert.Equal(3,(await context.Database.GetAppliedMigrationsAsync()).Count());
            Assert.Equal(before,await f.WalletFingerprint());
            Assert.Equal(4,await f.Scalar("SELECT count(*) FROM andril_security_authority.change_audit"));
        }
        await using(var f=await FinancialAuthorityDatabase.Create(seed:false))
        {
            await using var context=f.Authority();await context.GetService<IMigrator>().MigrateAsync("0");
            Assert.Empty(await context.Database.GetAppliedMigrationsAsync());
            Assert.Equal(0,await f.Scalar("SELECT count(*) FROM pg_tables WHERE schemaname='andril_security_authority' AND tablename IN ('sessions','wallet_read_eligibility','change_audit')"));
            await context.Database.MigrateAsync();Assert.Equal(4,(await context.Database.GetAppliedMigrationsAsync()).Count());
        }
    }
}
