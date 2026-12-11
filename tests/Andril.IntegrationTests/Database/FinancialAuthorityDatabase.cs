using System.Data;
using System.Security.Cryptography;
using System.Text;
using Andril.Common.Accounts;
using Andril.Economy.Wallet;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Andril.IntegrationTests.Database;

// Owns a random disposable database and five random roles. No existing database
// or role may be dropped. The upstream projection here is a controlled test
// dependency, NOT evidence of a deployed or synchronized Supabase provider.
internal sealed class FinancialAuthorityDatabase : IAsyncDisposable
{
    internal const string Issuer="https://financial-authority-test.supabase.co/auth/v1";
    private readonly string maintenance, database;
    private readonly string testRolePassword=Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private bool databaseCreated,rolesCreated;
    internal readonly string MigrationRole, ReaderRole, SessionRole, EligibilityRole, ProviderRole;
    internal string AdminConnection { get; }
    internal string MigrationConnection { get; }
    internal string ReaderConnection { get; }
    internal string SessionConnection { get; }
    internal string EligibilityConnection { get; }
    internal string ProviderConnection { get; }
    internal Guid SubjectA { get; }=Guid.NewGuid();
    internal Guid SubjectB { get; }=Guid.NewGuid();
    internal Guid AccountA { get; }=Guid.NewGuid();
    internal Guid AccountB { get; }=Guid.NewGuid();
    internal Guid SessionA { get; }=Guid.NewGuid();
    internal Guid SessionB { get; }=Guid.NewGuid();
    internal DateTimeOffset SessionExpiry { get; }=DateTimeOffset.UtcNow.AddMinutes(30);
    internal WalletAuthorityRequest A=>new(SubjectA,AccountA,SessionA);
    internal WalletAuthorityRequest B=>new(SubjectB,AccountB,SessionB);

    private FinancialAuthorityDatabase(NpgsqlConnectionStringBuilder settings)
    {
        maintenance=settings.ConnectionString;
        var suffix=Guid.NewGuid().ToString("N"); database="andril_m2_test_"+suffix;
        MigrationRole="m2_migrate_"+suffix; ReaderRole="m2_runtime_"+suffix;
        SessionRole="fa_session_"+suffix; EligibilityRole="fa_eligibility_"+suffix; ProviderRole="fa_provider_"+suffix;
        settings.Database=database; AdminConnection=settings.ConnectionString;
        string For(string role) { var value=new NpgsqlConnectionStringBuilder(settings.ConnectionString){Username=role,Password=testRolePassword}; return value.ConnectionString; }
        MigrationConnection=For(MigrationRole); ReaderConnection=For(ReaderRole); SessionConnection=For(SessionRole);
        EligibilityConnection=For(EligibilityRole); ProviderConnection=For(ProviderRole);
    }

    internal static async Task<FinancialAuthorityDatabase> Create(bool seed=true)
    {
        var settings=new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ANDRIL_M2_TEST_POSTGRES"));
        if (settings.Host is not ("localhost" or "127.0.0.1" or "::1") || settings.Database!="postgres")
            throw new InvalidOperationException("Requires an explicitly configured disposable loopback maintenance instance.");
        settings.Pooling=false; settings.IncludeErrorDetail=false;
        var f=new FinancialAuthorityDatabase(settings);
        try
        {
            await f.Sql(f.maintenance,string.Join(";",f.Roles.Select(r=>$"CREATE ROLE \"{r}\" LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE PASSWORD '{f.testRolePassword}'")));
            f.rolesCreated=true;
            // PostgreSQL 17's restricted CREATEROLE fixture does not implicitly
            // receive every SET/ownership capability for newly created roles.
            // Membership is granted only upward to this disposable bootstrap,
            // never between runtime/writer roles or into a deployment principal.
            await f.Sql(f.maintenance,"GRANT "+string.Join(",",f.Roles.Select(r=>$"\"{r}\""))+" TO CURRENT_USER");
            await f.Sql(f.maintenance,$"CREATE DATABASE \"{f.database}\" OWNER \"{f.MigrationRole}\"");
            f.databaseCreated=true;
            await f.Sql(f.AdminConnection,$"""
                CREATE SCHEMA IF NOT EXISTS auth;
                CREATE TABLE IF NOT EXISTS auth.sessions (
                    id uuid PRIMARY KEY,
                    user_id uuid NOT NULL,
                    not_after timestamptz NULL);
                REVOKE ALL ON SCHEMA auth FROM PUBLIC;
                REVOKE ALL ON TABLE auth.sessions FROM PUBLIC;
                GRANT USAGE ON SCHEMA auth TO "{f.MigrationRole}";
                GRANT SELECT ON auth.sessions TO "{f.MigrationRole}";
                """);
            await using (var accounts=new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>()
                .UseNpgsql(f.MigrationConnection,p=>p.MigrationsHistoryTable("__EFMigrationsHistory","andril_identity")).Options))
                await accounts.Database.MigrateAsync();
            await using (var economy=f.Economy(f.MigrationConnection)) await economy.Database.MigrateAsync();
            await using (var authority=f.Authority())
            {
                await authority.Database.MigrateAsync();
                if (authority.Database.HasPendingModelChanges()) throw new InvalidOperationException("Authority migration model is stale.");
            }
            if(!seed)return f;
            foreach (var pair in new[]{(f.SubjectA,f.AccountA),(f.SubjectB,f.AccountB)})
                await f.Sql(f.AdminConnection,"""
                    BEGIN;
                    SELECT set_config('andril.account',@p0::text,true),set_config('andril.subject',@p1::text,true);
                    INSERT INTO andril_identity.accounts(id,supabase_user_id,created_at_utc,updated_at_utc) VALUES(@p0,@p1,clock_timestamp(),clock_timestamp());
                    INSERT INTO andril_identity.account_owner_states(account_id,state,revision,changed_at_utc) VALUES(@p0,'Active',1,clock_timestamp());
                    COMMIT;
                    """,pair.Item2,pair.Item1);
            await f.Sql(f.AdminConnection,$"""
                GRANT USAGE ON SCHEMA andril_identity,andril_economy,andril_security_authority TO "{f.ReaderRole}";
                GRANT SELECT ON andril_identity.accounts,andril_identity.account_owner_states,
                    andril_security_authority.sessions,andril_security_authority.wallet_read_eligibility,
                    andril_economy.coin_wallets TO "{f.ReaderRole}";
                GRANT USAGE ON SCHEMA andril_security_authority TO "{f.SessionRole}","{f.EligibilityRole}";
                GRANT EXECUTE ON FUNCTION andril_security_authority.apply_session_event(uuid,uuid,uuid,uuid,text,bigint,timestamptz,text,text,text) TO "{f.SessionRole}";
                GRANT EXECUTE ON FUNCTION andril_security_authority.apply_eligibility_event(uuid,uuid,uuid,boolean,bigint,text,text) TO "{f.EligibilityRole}";
                CREATE SCHEMA qa_provider;
                REVOKE ALL ON SCHEMA qa_provider FROM PUBLIC;
                CREATE TABLE qa_provider.sessions(subject_id uuid,session_id uuid PRIMARY KEY,valid boolean NOT NULL,valid_until timestamptz NOT NULL,checkpoint text NOT NULL);
                CREATE FUNCTION qa_provider.current_session(p_subject uuid,p_session uuid)
                RETURNS TABLE(subject_id uuid,session_id uuid,issuer text,valid boolean,valid_until timestamptz,checkpoint text)
                LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS $projection$
                  SELECT s.subject_id,s.session_id,'{Issuer}'::text,s.valid,s.valid_until,s.checkpoint
                  FROM qa_provider.sessions s WHERE s.subject_id=p_subject AND s.session_id=p_session
                $projection$;
                REVOKE ALL ON FUNCTION qa_provider.current_session(uuid,uuid) FROM PUBLIC;
                GRANT USAGE ON SCHEMA qa_provider TO "{f.ProviderRole}";
                GRANT EXECUTE ON FUNCTION qa_provider.current_session(uuid,uuid) TO "{f.ProviderRole}";
                """);
            foreach (var binding in new[]{f.A,f.B})
            {
                await f.SessionEvent(binding,"register",0);
                await f.Eligibility(binding,true,0);
                await f.Sql(f.AdminConnection,"INSERT INTO qa_provider.sessions VALUES(@p0,@p1,true,clock_timestamp()+interval '1 hour','controlled-fixture')",binding.Subject,binding.Session);
            }
            await using (var economy=f.Economy(f.AdminConnection))
            {
                var wallets=new PostgresCoinWalletRepository(economy);
                await wallets.ExecuteCreditAsync(f.AccountA,111,CoinTransactionType.PurchaseCredit,"fixture","source-a",null,DateTimeOffset.UtcNow);
                await wallets.ExecuteCreditAsync(f.AccountB,377,CoinTransactionType.PurchaseCredit,"fixture","source-b",null,DateTimeOffset.UtcNow);
            }
            return f;
        }
        catch { await f.DisposeAsync(); throw; }
    }

    internal FinancialAuthorityDbContext Authority()=>new(new DbContextOptionsBuilder<FinancialAuthorityDbContext>()
        .UseNpgsql(MigrationConnection,p=>p.MigrationsHistoryTable(FinancialAuthorityDbContext.History,FinancialAuthorityDbContext.Schema)).Options);
    internal EconomyDbContext Economy(string connection)=>new(new DbContextOptionsBuilder<EconomyDbContext>()
        .UseNpgsql(connection,p=>p.MigrationsHistoryTable("__EFMigrationsHistory_Economy","andril_economy")).Options);
    internal async Task<long> SessionEvent(WalletAuthorityRequest request,string operation,long expected,Guid? eventId=null)
    {
        await using var connection=new NpgsqlConnection(SessionConnection); await connection.OpenAsync();
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var result=await PostgresAuthorityRegistry.ApplySessionAsync(connection,transaction,eventId??Guid.NewGuid(),request,operation,expected,
            operation is "register" or "renew" ? SessionExpiry : null,"verified-test-source","test-synchronizer","test-decision");
        await transaction.CommitAsync(); return result;
    }
    internal async Task<long> Eligibility(WalletAuthorityRequest request,bool allowed,long expected,Guid? eventId=null)
    {
        await using var connection=new NpgsqlConnection(EligibilityConnection); await connection.OpenAsync();
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var result=await PostgresAuthorityRegistry.ApplyEligibilityAsync(connection,transaction,eventId??Guid.NewGuid(),request.Subject,request.Account,
            allowed,expected,"test-m6-writer","test-decision");
        await transaction.CommitAsync(); return result;
    }
    internal async Task Sql(string connectionString,string text,params object[] values)
    {
        await using var connection=new NpgsqlConnection(connectionString); await connection.OpenAsync();
        await using var command=new NpgsqlCommand(text,connection);
        for(var i=0;i<values.Length;i++) command.Parameters.AddWithValue("p"+i,values[i]);
        await command.ExecuteNonQueryAsync();
    }
    internal Task SetLifecycle(WalletAuthorityRequest request,string state)=>Sql(AdminConnection,"""
        BEGIN;
        SELECT pg_advisory_xact_lock(hashtextextended(@p0::text,0)),set_config('andril.subject',@p0::text,true),set_config('andril.account',@p1::text,true);
        UPDATE andril_identity.account_owner_states SET state=@p2,revision=revision+1,changed_at_utc=clock_timestamp() WHERE account_id=@p1;
        COMMIT;
        """,request.Subject,request.Account,state);
    internal async Task<long> Scalar(string text,params object[] values)
    {
        await using var connection=new NpgsqlConnection(AdminConnection); await connection.OpenAsync();
        await using var command=new NpgsqlCommand(text,connection);
        for(var i=0;i<values.Length;i++) command.Parameters.AddWithValue("p"+i,values[i]);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
    internal async Task<string> WalletFingerprint()
    {
        await using var connection=new NpgsqlConnection(AdminConnection); await connection.OpenAsync();
        await using var command=new NpgsqlCommand("""
            SELECT coalesce((SELECT jsonb_agg(to_jsonb(w) ORDER BY account_id)::text FROM andril_economy.coin_wallets w),'[]')
              ||coalesce((SELECT jsonb_agg(to_jsonb(t) ORDER BY id)::text FROM andril_economy.coin_transactions t),'[]')
            """,connection);
        var raw=(string)(await command.ExecuteScalarAsync())!;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }
    private string[] Roles=>[ReaderRole,SessionRole,EligibilityRole,ProviderRole,MigrationRole];
    public async ValueTask DisposeAsync()
    {
        await using var connection=new NpgsqlConnection(maintenance); await connection.OpenAsync();
        if(databaseCreated)
        {
            await DisposablePostgresCleanup.DrainAndDropAsync(maintenance,database);
        }
        foreach(var role in rolesCreated ? Roles : [])
        {
            // Identifiers are generated here and share this fixture's random suffix.
            await using var drop=new NpgsqlCommand($"DROP ROLE IF EXISTS \"{role}\"",connection); await drop.ExecuteNonQueryAsync();
        }
    }
}
