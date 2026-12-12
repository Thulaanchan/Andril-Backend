using System.Text.Json;
using System.Data;
using Andril.API.Authorization.Admin;
using Andril.API.Authorization.Economy;
using Andril.API.Authentication;
using Andril.API.Extensions;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Npgsql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed partial class FinancialAuthorityPostgresTests
{
    private const string Wallet="/api/v1/economy/wallet";

    [LocalPostgresFact]
    public async Task AdminSessionValidatorRequiresActiveOwnedRevision()
    {
        await using var f = await FinancialAuthorityDatabase.Create();

        async Task<bool> Active(string? readerConnection, Guid subject, Guid session)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AccountSessions:Enabled"] = "true",
                ["AccountSessions:RevisionReaderConnectionString"] = readerConnection,
                ["Admin:Runtime:Enabled"] = "true",
                ["Admin:Runtime:RuntimeRole"] = f.ReaderRole,
                ["ConnectionStrings:AndrilAccounts"] = f.ReaderConnection,
            }).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IProviderCurrentSessionReader, PositiveProviderProjection>();
            services.AddVerifiedAccountSessions(configuration);
            services.AddVerifiedAdminRuntime(configuration);
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var validator = scope.ServiceProvider.GetRequiredService<IAdminProviderSessionValidator>();
            return await validator.IsCurrentSessionActiveAsync(subject, session, CancellationToken.None);
        }

        Assert.True(await Active(f.ReaderConnection, f.SubjectA, f.SessionA));
        Assert.False(await Active(f.ReaderConnection, f.SubjectA, Guid.NewGuid()));
        Assert.False(await Active(f.ReaderConnection, f.SubjectA, f.SessionB));
        Assert.False(await Active(null, f.SubjectA, f.SessionA));
        Assert.False(await Active(f.AdminConnection, f.SubjectA, f.SessionA));
        var missingDatabase = new NpgsqlConnectionStringBuilder(f.ReaderConnection)
        {
            Database = "missing_" + Guid.NewGuid().ToString("N"),
        };
        Assert.False(await Active(missingDatabase.ConnectionString, f.SubjectA, f.SessionA));

        await f.Sql(f.AdminConnection,
            "UPDATE andril_security_authority.sessions SET established_at=clock_timestamp()-interval '2 seconds', expires_at=clock_timestamp()-interval '1 second' WHERE session_id=@p0",
            f.SessionB);
        Assert.False(await Active(f.ReaderConnection, f.SubjectB, f.SessionB));
        Assert.Equal(2L, await f.SessionEvent(f.A, "revoke", 1));
        Assert.False(await Active(f.ReaderConnection, f.SubjectA, f.SessionA));
    }

    private sealed class PositiveProviderProjection : IProviderCurrentSessionReader
    {
        public Task<ProviderCurrentSession> ReadAsync(Guid subject, Guid session, CancellationToken token) =>
            Task.FromResult(new ProviderCurrentSession(subject, session, true, null, "controlled-fixture"));
    }

    [LocalPostgresFact]
    public async Task CurrentSessionExposesOnlyOwnedAuthoritativeRevision()
    {
        await using var f = await FinancialAuthorityDatabase.Create();
        await using (var unscoped = new NpgsqlConnection(f.ReaderConnection))
        {
            await unscoped.OpenAsync();
            await using var query = new NpgsqlCommand(
                "SELECT id FROM andril_identity.accounts WHERE supabase_user_id=@subject", unscoped);
            query.Parameters.AddWithValue("subject", f.SubjectA);
            Assert.Null(await query.ExecuteScalarAsync());
        }
        using var app = new FinancialAuthorityMainHost(f);
        app.Overrides["AccountSessions:Enabled"] = "true";
        app.Overrides["ConnectionStrings:FinancialSessionRevisionReader"] = f.ReaderConnection;
        app.Overrides["ConnectionStrings:FinancialSessionAuthorityWriter"] = f.SessionConnection;
        using var client = app.CreateClient();

        var openApi = await app.Send("/openapi/v1.json");
        Assert.Equal(200, openApi.Response.StatusCode);
        using (var document = JsonDocument.Parse(await FinancialAuthorityMainHost.Body(openApi)))
        {
            var routes = document.RootElement.GetProperty("paths");
            var current = routes.GetProperty("/api/v1/account/sessions/current")
                .GetProperty("get").GetProperty("responses").GetProperty("200")
                .GetProperty("content").GetProperty("application/json");
            Assert.True(current.TryGetProperty("schema", out _));
            var revoke = routes.GetProperty("/api/v1/account/sessions/revoke").GetProperty("post");
            Assert.Contains(revoke.GetProperty("parameters").EnumerateArray(), p =>
                p.GetProperty("name").GetString() == "Idempotency-Key" &&
                p.GetProperty("required").GetBoolean());
            Assert.True(revoke.GetProperty("requestBody").GetProperty("required").GetBoolean());
            Assert.True(revoke.GetProperty("responses").GetProperty("200")
                .GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
        }

        var own = await app.Send("/api/v1/account/sessions/current", app.Access(f.SubjectA, f.SessionA));
        Assert.Equal(200, own.Response.StatusCode);
        using (var json = JsonDocument.Parse(await FinancialAuthorityMainHost.Body(own)))
        {
            Assert.True(json.RootElement.GetProperty("valid").GetBoolean());
            Assert.Equal(f.SessionA, json.RootElement.GetProperty("sessionId").GetGuid());
            Assert.Equal(1L, json.RootElement.GetProperty("revision").GetInt64());
        }

        var foreign = await app.Send("/api/v1/account/sessions/current", app.Access(f.SubjectA, f.SessionB));
        Assert.NotEqual(200, foreign.Response.StatusCode);
        Assert.DoesNotContain("\"revision\":", await FinancialAuthorityMainHost.Body(foreign));

        using (var writerAsReader = new FinancialAuthorityMainHost(f))
        {
            writerAsReader.Overrides["AccountSessions:Enabled"] = "true";
            writerAsReader.Overrides["ConnectionStrings:FinancialSessionRevisionReader"] = f.SessionConnection;
            using var writerClient = writerAsReader.CreateClient();
            var denied = await writerAsReader.Send(
                "/api/v1/account/sessions/current", writerAsReader.Access(f.SubjectA, f.SessionA));
            Assert.Equal(503, denied.Response.StatusCode);
            Assert.DoesNotContain("\"revision\":", await FinancialAuthorityMainHost.Body(denied));
        }

        Assert.Equal(2, await f.SessionEvent(f.A, "revoke", 1));
        var revoked = await app.Send("/api/v1/account/sessions/current", app.Access(f.SubjectA, f.SessionA));
        Assert.Equal(403, revoked.Response.StatusCode);
        Assert.DoesNotContain("\"revision\":", await FinancialAuthorityMainHost.Body(revoked));
    }

    [LocalPostgresFact]
    public async Task ActualMainProgramUsesLiveAdapterAndTwoOwnedPersistedBalancesWithoutMutations()
    {
        await using var f=await FinancialAuthorityDatabase.Create();
        var before=await f.WalletFingerprint();
        using var app=new FinancialAuthorityMainHost(f); using var client=app.CreateClient();
        var configuration=app.Services.GetRequiredService<IConfiguration>();
        Assert.True(configuration.GetValue<bool>("FinancialAuthority:ControlledQaWalletRead"),"QA configuration missing");
        Assert.True(MainApplicationWalletReadExtensions.HasLocalWalletDatabaseConfiguration(configuration),"Local database binding missing");
        Assert.True(PostgresProviderCurrentSessionReader.IsConfigured(configuration),"Provider projection configuration missing");
        using(var scope=app.Services.CreateScope())
            Assert.IsType<LiveWalletReadAuthority>(scope.ServiceProvider.GetRequiredService<IPhase04FinancialAuthority>());
        var tokenA=app.Access(f.SubjectA,f.SessionA);var tokenB=app.Access(f.SubjectB,f.SessionB);
        foreach(var pair in new[]{(f.AccountA,tokenA),(f.AccountB,tokenB)})
        {
            var expected=await f.Scalar("SELECT balance FROM andril_economy.coin_wallets WHERE account_id=@p0",pair.Item1);
            for(var i=0;i<3;i++)
            {
                var response=await app.Send(Wallet,pair.Item2);
                Assert.Equal(200,response.Response.StatusCode);
                Assert.Equal("no-store",response.Response.Headers.CacheControl.ToString());
                using var json=JsonDocument.Parse(await FinancialAuthorityMainHost.Body(response));
                Assert.Equal(expected,json.RootElement.GetProperty("coins").GetInt64());
                if(i==0)output.WriteLine($"CONTROLLED-UPSTREAM {(pair.Item1==f.AccountA?"A":"B")}: HTTP 200; persisted coins={expected}; response coins={json.RootElement.GetProperty("coins").GetInt64()}");
            }
        }
        var injected=await app.Send(Wallet+"?account_id="+f.AccountB,tokenA);
        Assert.Equal(200,injected.Response.StatusCode);
        using(var json=JsonDocument.Parse(await FinancialAuthorityMainHost.Body(injected)))
            Assert.Equal(await f.Scalar("SELECT balance FROM andril_economy.coin_wallets WHERE account_id=@p0",f.AccountA),json.RootElement.GetProperty("coins").GetInt64());
        var openapi=await app.Send("/openapi/v1.json"); Assert.Equal(200,openapi.Response.StatusCode);
        using(var json=JsonDocument.Parse(await FinancialAuthorityMainHost.Body(openapi)))
        {
            var paths=json.RootElement.GetProperty("paths");
            Assert.True(paths.GetProperty(Wallet).TryGetProperty("get",out _));
            var operations=paths.EnumerateObject().Sum(p=>p.Value.EnumerateObject().Count(o=>o.Name is "get" or "post" or "put" or "patch" or "delete"));
            Assert.True(paths.GetProperty("/health/ready").TryGetProperty("get",out _));
            const int expectedOpenApiOperations = 26;
            Assert.Equal(expectedOpenApiOperations,operations);
            Assert.DoesNotContain(paths.EnumerateObject(),p=>p.Name.Contains("/purchases")||p.Name.Contains("/premium")||p.Name.Contains("/lifecycle")||p.Name.Contains("/additional"));
        }
        Assert.Equal(before,await f.WalletFingerprint());
        output.WriteLine("CONTROLLED-UPSTREAM: OpenAPI 26 operations; wallet and ledger fingerprints unchanged. Real Supabase QA provider NOT verified.");
    }

    [LocalPostgresFact]
    public async Task MainHostRejectsInvalidSessionIdentityRestrictionsAndUnavailableSources()
    {
        await using var f=await FinancialAuthorityDatabase.Create();var before=await f.WalletFingerprint();
        using var app=new FinancialAuthorityMainHost(f);using var client=app.CreateClient();
        var valid=app.Access(f.SubjectA,f.SessionA);
        async Task Expect(int status,string? token,string scenario)
        {
            var response=await app.Send(Wallet,token);var body=await FinancialAuthorityMainHost.Body(response);
            Assert.True(response.Response.StatusCode==status,$"{scenario}: expected {status}, actual {response.Response.StatusCode}");
            Assert.DoesNotContain("Host=",body);Assert.DoesNotContain("Password=",body);
            Assert.DoesNotContain(f.AccountA.ToString(),body);Assert.DoesNotContain(f.AccountB.ToString(),body);
            Assert.DoesNotContain("coins",body);
            output.WriteLine($"CONTROLLED-UPSTREAM {scenario}: HTTP {response.Response.StatusCode}; no balance or private identifiers returned.");
        }
        await Expect(401,null,"FA-QA-02");
        var parts=valid.Split('.');parts[2]=(parts[2][0]=='A'?"B":"A")+parts[2][1..];
        await Expect(401,string.Join('.',parts),"FA-QA-03");
        await Expect(401,app.Access(f.SubjectA,f.SessionA,expired:true),"FA-QA-04 JWT expiry");
        await Expect(401,app.Access(f.SubjectA,f.SessionA,omitSession:true),"missing verified session identifier");
        app.Unconfirmed=true;await Expect(403,valid,"FA-QA-09");app.Unconfirmed=false;
        app.ForeignConfirmation=true;await Expect(401,valid,"foreign current user confirmation");app.ForeignConfirmation=false;
        await Expect(403,app.Access(Guid.NewGuid(),Guid.NewGuid()),"FA-QA-08 missing account");
        await Expect(503,app.Access(f.SubjectA,f.SessionB),"FA-QA-11 substituted foreign session");
        await f.Eligibility(f.A,false,1);await Expect(403,valid,"FA-QA-10");
        await f.Eligibility(f.A,true,2);
        foreach(var state in new[]{"Suspended","Deactivated"})
        {
            await f.SetLifecycle(f.A,state);
            await Expect(403,valid,state=="Suspended"?"FA-QA-06":"FA-QA-07");
        }
        await f.SetLifecycle(f.A,"Active");
        await f.Sql(f.AdminConnection,"UPDATE qa_provider.sessions SET valid=false WHERE session_id=@p0",f.SessionA);
        await Expect(401,valid,"FA-QA-05 provider denial");
        await f.Sql(f.AdminConnection,"UPDATE qa_provider.sessions SET valid=true WHERE session_id=@p0",f.SessionA);
        await f.Sql(f.AdminConnection,$"REVOKE EXECUTE ON FUNCTION qa_provider.current_session(uuid,uuid) FROM \"{f.ProviderRole}\"");
        await Expect(503,valid,"FA-QA-14");
        await f.Sql(f.AdminConnection,$"GRANT EXECUTE ON FUNCTION qa_provider.current_session(uuid,uuid) TO \"{f.ProviderRole}\"");
        await f.SessionEvent(f.A,"revoke",1);await Expect(403,valid,"FA-QA-05 local committed revocation");
        await f.SetLifecycle(f.B,"Deleted");
        await Expect(403,app.Access(f.SubjectB,f.SessionB),"FA-QA-08 deleted");
        Assert.Equal(before,await f.WalletFingerprint());
    }

    [LocalPostgresFact]
    public async Task ProviderRevocationCommittedDuringAwaitIsObservedBeforeResponseRelease()
    {
        await using var f=await FinancialAuthorityDatabase.Create();var before=await f.WalletFingerprint();
        using var app=new FinancialAuthorityMainHost(f);using var client=app.CreateClient();
        var paused=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.BeforeUserResponse=async (call,token)=>{if(call==3){paused.TrySetResult();await resume.Task.WaitAsync(token);}};
        var response=app.Send(Wallet,app.Access(f.SubjectA,f.SessionA));
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await f.Sql(f.AdminConnection,"UPDATE qa_provider.sessions SET valid=false WHERE session_id=@p0",f.SessionA);
        resume.TrySetResult();
        Assert.Equal(401,(await response.WaitAsync(TimeSpan.FromSeconds(15))).Response.StatusCode);
        Assert.Equal(before,await f.WalletFingerprint());
    }

    [LocalPostgresFact]
    public async Task AllLocalAuthorityWritersWaitForReadFenceAndDenySubsequentRequests()
    {
        foreach(var kind in new[]{"session","eligibility","lifecycle"})
        {
            await using var f=await FinancialAuthorityDatabase.Create();var before=await f.WalletFingerprint();
            await using var reader=new NpgsqlConnection(f.ReaderConnection);await reader.OpenAsync();
            await using var readTx=await reader.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var observation=await PostgresAuthorityRegistry.ReadAsync(reader,readTx,f.A,true);
            Assert.Equal(WalletAuthorityPrerequisiteResult.Satisfied,WalletAuthorityPrerequisites.Check(f.A,observation.Session,observation.Account,DateTimeOffset.UtcNow));
            await using var writer=new NpgsqlConnection(kind=="session"?f.SessionConnection:kind=="eligibility"?f.EligibilityConnection:f.AdminConnection);
            await writer.OpenAsync();await using var writeTx=await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using var readerPidCommand=new NpgsqlCommand("SELECT pg_backend_pid()",reader,readTx);
            var readerPid=(int)(await readerPidCommand.ExecuteScalarAsync())!;
            await using var writerPidCommand=new NpgsqlCommand("SELECT pg_backend_pid()",writer,writeTx);
            var writerPid=(int)(await writerPidCommand.ExecuteScalarAsync())!;
            // Controlled stand-in for the external administrative lifecycle driver
            // uses the exact existing PostgresAccountOwnerLifecycleStore fence.
            await using var lifecycle=new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@subject,0)),set_config('andril.subject',@subject,true),set_config('andril.account',@account::text,true); UPDATE andril_identity.account_owner_states SET state='Suspended',revision=revision+1,changed_at_utc=clock_timestamp() WHERE account_id=@account",writer,writeTx);
            lifecycle.Parameters.AddWithValue("subject",f.SubjectA.ToString());lifecycle.Parameters.AddWithValue("account",f.AccountA);
            async Task<long> ChangeLifecycle()=>await lifecycle.ExecuteNonQueryAsync();
            var update=kind switch
            {
                "session"=>PostgresAuthorityRegistry.ApplySessionAsync(writer,writeTx,Guid.NewGuid(),f.A,"revoke",1,null,"controlled-test-source","test-sync","test"),
                "eligibility"=>PostgresAuthorityRegistry.ApplyEligibilityAsync(writer,writeTx,Guid.NewGuid(),f.SubjectA,f.AccountA,false,1,"test-m6","test"),
                _=>ChangeLifecycle()
            };
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while(await f.Scalar("SELECT @p0=ANY(pg_blocking_pids(@p1))",readerPid,writerPid)==0)
            {deadline.Token.ThrowIfCancellationRequested();await Task.Delay(10,deadline.Token);}
            Assert.False(update.IsCompleted);
            await readTx.CommitAsync();await update.WaitAsync(deadline.Token);await writeTx.CommitAsync();
            using var app=new FinancialAuthorityMainHost(f);using var client=app.CreateClient();
            Assert.Equal(403,(await app.Send(Wallet,app.Access(f.SubjectA,f.SessionA))).Response.StatusCode);
            Assert.Equal(before,await f.WalletFingerprint());
        }
    }

    [LocalPostgresFact]
    public async Task ConcurrentReadsRemainOwnedAndCancellationDoesNotChangeAssets()
    {
        await using var f=await FinancialAuthorityDatabase.Create();var before=await f.WalletFingerprint();
        using var app=new FinancialAuthorityMainHost(f);using var client=app.CreateClient();
        var a=app.Access(f.SubjectA,f.SessionA);var b=app.Access(f.SubjectB,f.SessionB);
        var expectedA=await f.Scalar("SELECT balance FROM andril_economy.coin_wallets WHERE account_id=@p0",f.AccountA);
        var expectedB=await f.Scalar("SELECT balance FROM andril_economy.coin_wallets WHERE account_id=@p0",f.AccountB);
        await Task.WhenAll(Enumerable.Range(0,12).Select(async i=>
        {
            var response=await app.Send(Wallet,i%2==0?a:b);Assert.Equal(200,response.Response.StatusCode);
            using var json=JsonDocument.Parse(await FinancialAuthorityMainHost.Body(response));
            Assert.Equal(i%2==0?expectedA:expectedB,json.RootElement.GetProperty("coins").GetInt64());
        }));
        var paused=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.BeforeUserResponse=async (_,token)=>{paused.TrySetResult();await Task.Delay(Timeout.Infinite,token);};
        using var cancel=new CancellationTokenSource();var request=app.Send(Wallet,a,cancel.Token);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(15));cancel.Cancel();
        try
        {
            var response=await request;
            Assert.Equal(499,response.Response.StatusCode);
            Assert.DoesNotContain("coins",await FinancialAuthorityMainHost.Body(response));
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested) { }
        catch(IOException) when(cancel.IsCancellationRequested) { }
        Assert.Equal(before,await f.WalletFingerprint());
    }

    [LocalPostgresFact]
    public async Task MissingAuthoritiesExpiredRecordsAndDatabaseFailureNeverFabricateBalances()
    {
        await using var f=await FinancialAuthorityDatabase.Create();var before=await f.WalletFingerprint();
        using var app=new FinancialAuthorityMainHost(f);using var client=app.CreateClient();
        var legacy=new WalletAuthorityRequest(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
        await f.Sql(f.AdminConnection,"""
            BEGIN;
            SELECT set_config('andril.account',@p0::text,true),set_config('andril.subject',@p1::text,true);
            INSERT INTO andril_identity.accounts VALUES(@p0,@p1,clock_timestamp(),clock_timestamp());
            INSERT INTO andril_identity.account_owner_states VALUES(@p0,'Active',1,clock_timestamp());
            INSERT INTO qa_provider.sessions VALUES(@p1,@p2,true,clock_timestamp()+interval '1 hour','controlled-fixture');
            COMMIT;
            """,legacy.Account,legacy.Subject,legacy.Session);
        var token=app.Access(legacy.Subject,legacy.Session);
        Assert.Equal(503,(await app.Send(Wallet,token)).Response.StatusCode);
        await f.SessionEvent(legacy,"register",0);
        Assert.Equal(503,(await app.Send(Wallet,token)).Response.StatusCode);
        await f.Eligibility(legacy,true,0);
        var missingWallet=await app.Send(Wallet,token);Assert.Equal(200,missingWallet.Response.StatusCode);
        using(var json=JsonDocument.Parse(await FinancialAuthorityMainHost.Body(missingWallet)))
            Assert.Equal(0,json.RootElement.GetProperty("coins").GetInt64());
        Assert.Equal(0,await f.Scalar("SELECT count(*) FROM andril_economy.coin_wallets WHERE account_id=@p0",legacy.Account));
        await f.Sql(f.AdminConnection,"UPDATE andril_security_authority.sessions SET established_at=clock_timestamp()-interval '1 hour',expires_at=clock_timestamp()-interval '1 minute' WHERE session_id=@p0",f.SessionA);
        Assert.Equal(403,(await app.Send(Wallet,app.Access(f.SubjectA,f.SessionA))).Response.StatusCode);
        using(var unavailable=new FinancialAuthorityMainHost(f))
        {
            var probe=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);probe.Start();
            var port=((System.Net.IPEndPoint)probe.LocalEndpoint).Port;probe.Stop();
            var disconnected=new NpgsqlConnectionStringBuilder(f.ReaderConnection){Port=port,Timeout=1};
            unavailable.Overrides["ConnectionStrings:AndrilAccounts"]=disconnected.ConnectionString;
            unavailable.Overrides["ConnectionStrings:AndrilEconomy"]=disconnected.ConnectionString;
            using var http=unavailable.CreateClient();var response=await unavailable.Send(Wallet,unavailable.Access(f.SubjectB,f.SessionB));
            Assert.Equal(503,response.Response.StatusCode);
            var body=await FinancialAuthorityMainHost.Body(response);Assert.DoesNotContain("coins",body);Assert.DoesNotContain("Host=",body);
        }
        Assert.Equal(before,await f.WalletFingerprint());
    }

    [LocalPostgresFact]
    public async Task PrivilegedOrWriterCapableRuntimeConnectionsAreRejected()
    {
        await using var f=await FinancialAuthorityDatabase.Create();var before=await f.WalletFingerprint();
        foreach(var connection in new[]{f.AdminConnection,f.MigrationConnection})
        {
            using var app=new FinancialAuthorityMainHost(f);
            app.Overrides["ConnectionStrings:AndrilAccounts"]=connection;
            app.Overrides["ConnectionStrings:AndrilEconomy"]=connection;
            using var client=app.CreateClient();var response=await app.Send(Wallet,app.Access(f.SubjectA,f.SessionA));
            Assert.Equal(503,response.Response.StatusCode);
            Assert.DoesNotContain("coins",await FinancialAuthorityMainHost.Body(response));
        }
        await f.Sql(f.AdminConnection,$"GRANT EXECUTE ON FUNCTION andril_security_authority.apply_eligibility_event(uuid,uuid,uuid,boolean,bigint,text,text) TO \"{f.ReaderRole}\"");
        using(var app=new FinancialAuthorityMainHost(f))
        {
            using var client=app.CreateClient();Assert.Equal(503,(await app.Send(Wallet,app.Access(f.SubjectA,f.SessionA))).Response.StatusCode);
        }
        Assert.Equal(before,await f.WalletFingerprint());
    }

    [LocalPostgresFact]
    public async Task CurrentProviderPolicyHandlesNoAdditionalLimitAndRejectsExpiredOrInconsistentEvidence()
    {
        await using var f=await FinancialAuthorityDatabase.Create();var before=await f.WalletFingerprint();
        using var app=new FinancialAuthorityMainHost(f);using var client=app.CreateClient();var token=app.Access(f.SubjectA,f.SessionA);
        await f.Sql(f.AdminConnection,"ALTER TABLE qa_provider.sessions ALTER COLUMN valid_until DROP NOT NULL; UPDATE qa_provider.sessions SET valid_until=NULL WHERE session_id=@p0",f.SessionA);
        Assert.Equal(200,(await app.Send(Wallet,token)).Response.StatusCode);
        await f.Sql(f.AdminConnection,"UPDATE qa_provider.sessions SET valid_until=clock_timestamp()-interval '1 minute' WHERE session_id=@p0",f.SessionA);
        Assert.Equal(401,(await app.Send(Wallet,token)).Response.StatusCode);
        await f.Sql(f.AdminConnection,"UPDATE qa_provider.sessions SET valid_until=clock_timestamp()+interval '1 hour',checkpoint='' WHERE session_id=@p0",f.SessionA);
        Assert.Equal(503,(await app.Send(Wallet,token)).Response.StatusCode);
        Assert.Equal(before,await f.WalletFingerprint());
    }
}
