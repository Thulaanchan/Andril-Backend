using System.Security.Cryptography;
using System.Security.Claims;
using Andril.API.Authorization.Admin;
using Andril.API.Authentication;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Deployment;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class AdminBootstrapOwnerScopePostgresTests
{
    [LocalPostgresFact]
    public async Task FirstOperatorRequiresAnActiveExactOwnerUnderForceRls()
    {
        await using var fixture = await FinancialAuthorityDatabase.Create();
        await using var accounts = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql(fixture.MigrationConnection, options => options.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity"))
            .Options);
        await accounts.GetService<IMigrator>().MigrateAsync("20261205010000_AccountsRuntimeOperationGrants");
        await fixture.SetLifecycle(fixture.B, "Suspended");
        var previous = Environment.GetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar);
        Environment.SetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar,
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        var expiry = DateTimeOffset.UtcNow.AddDays(1);
        var requestKey = Guid.NewGuid();
        try
        {
            Task<AdminGrantMutationResult> Apply(Guid key, Guid subject, Guid? account = null) =>
                AdminBootstrapService.BootstrapFirstOperatorAsync(fixture.MigrationConnection, key,
                    subject, expiry, targetAccount: account);

            // Reproduce the hosted failure using the non-BYPASSRLS routine owner.
            Assert.Equal(AdminGrantMutationResult.Denied, await Apply(Guid.NewGuid(), fixture.SubjectA));
            Assert.Equal(AdminGrantMutationResult.Denied, await Apply(Guid.NewGuid(), fixture.SubjectA, fixture.AccountB));
            Assert.Equal(AdminGrantMutationResult.Denied, await Apply(Guid.NewGuid(), fixture.SubjectB, fixture.AccountB));
            Assert.Equal(0, await fixture.Scalar("SELECT count(*) FROM andril_identity.admin_permission_grants"));
            Assert.Equal(0, await fixture.Scalar("SELECT count(*) FROM andril_identity.admin_permission_grant_audit"));

            Assert.Equal(AdminGrantMutationResult.Applied, await Apply(requestKey, fixture.SubjectA, fixture.AccountA));
            Assert.Equal(AdminGrantMutationResult.Replayed, await Apply(requestKey, fixture.SubjectA, fixture.AccountA));
            Assert.Equal(AdminGrantMutationResult.Conflict, await Apply(requestKey, fixture.SubjectA, fixture.AccountB));
            Assert.Equal(AdminGrantMutationResult.Conflict, await Apply(Guid.NewGuid(), fixture.SubjectA, fixture.AccountA));
            Assert.Equal(1, await fixture.Scalar("""
                SELECT count(*) FROM andril_identity.admin_permission_grants
                WHERE subject_id=@p0 AND permission='admin.grant.issue' AND module_scope='' AND active
                  AND expires_at_utc > now() AND expires_at_utc <= granted_at_utc + interval '1 day'
                """, fixture.SubjectA));
            Assert.Equal(1, await fixture.Scalar("SELECT count(*) FROM andril_identity.admin_permission_grants"));
            Assert.Equal(1, await fixture.Scalar("SELECT count(*) FROM andril_identity.admin_permission_grant_audit"));

            // Live grant follow-up requires distinct scopes for the operator and
            // target. Prove the residual canonical function issue with both Active.
            await fixture.SetLifecycle(fixture.B, "Active");
            await using var connection = new NpgsqlConnection(fixture.MigrationConnection);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            async Task<string?> GrantWithScope(Guid subject, Guid account)
            {
                await using var scope = new NpgsqlCommand("""
                    SELECT set_config('andril.subject',@subject,true),set_config('andril.account',@account,true)
                    """, connection, transaction);
                scope.Parameters.AddWithValue("subject", subject.ToString("D"));
                scope.Parameters.AddWithValue("account", account.ToString("D"));
                await scope.ExecuteNonQueryAsync();
                await using var grant = new NpgsqlCommand("""
                    SELECT outcome FROM andril_identity.admin_apply_grant_change(
                        @key,@issuer,@target,'system.health.read','','Grant',@hash,clock_timestamp(),@expiry)
                    """, connection, transaction);
                grant.Parameters.AddWithValue("key", Guid.NewGuid());
                grant.Parameters.AddWithValue("issuer", fixture.SubjectA);
                grant.Parameters.AddWithValue("target", fixture.SubjectB);
                grant.Parameters.AddWithValue("hash", new string('A', 64));
                grant.Parameters.AddWithValue("expiry", expiry);
                return (string?)await grant.ExecuteScalarAsync();
            }
            Assert.Equal("Denied:TargetState", await GrantWithScope(fixture.SubjectA, fixture.AccountA));
            Assert.Equal("Denied:OperatorPerm", await GrantWithScope(fixture.SubjectB, fixture.AccountB));
            await transaction.RollbackAsync();

            // Deploy the corrective migration only on this disposable instance.
            await AdminGrantCorrectionDeployment.ApplyAsync(connection);
            await Assert.ThrowsAsync<InvalidOperationException>(() => AdminGrantCorrectionDeployment.ApplyAsync(connection));
            await fixture.Sql(fixture.AdminConnection, $"""
                GRANT "{fixture.ProviderRole}" TO "{fixture.ReaderRole}" WITH INHERIT FALSE, SET TRUE;
                GRANT USAGE ON SCHEMA andril_identity TO "{fixture.ProviderRole}";
                GRANT EXECUTE ON FUNCTION andril_identity.admin_permission_current(uuid,text,text),
                  andril_identity.admin_apply_grant_change(uuid,uuid,uuid,text,text,text,text,timestamptz,timestamptz),
                  andril_identity.admin_list_grant_audit(uuid,integer) TO "{fixture.ProviderRole}";
                """);
            await using(var baseRole = new NpgsqlConnection(fixture.ReaderConnection))
            {
                await baseRole.OpenAsync();
                await using var restricted = new NpgsqlCommand("""
                    SELECT has_function_privilege(current_user, 'andril_identity.admin_permission_current(uuid,text,text)', 'EXECUTE')
                    """,baseRole);
                Assert.Equal(false,await restricted.ExecuteScalarAsync());
            }
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            {
                ["Admin:Runtime:Enabled"]="true",
                ["Admin:Runtime:RuntimeRole"]=fixture.ProviderRole,
                ["ConnectionStrings:AndrilAccounts"]=fixture.ReaderConnection
            }).Build();
            var issuer=Context(fixture.SubjectA);
            var issuerUser=new HttpCurrentUser(issuer);
            var issuerIdentity=new OnboardingIdentity(issuer);
            var mfa=new ConfirmedMfa();
            var authority=new PostgresAdminGrantMutationAuthority(mfa,issuerUser,issuerIdentity,issuer,config);
            var engine=new AdminGrantLifecycle(issuerUser,issuerIdentity,issuer,mfa,authority,config,TimeProvider.System);
            foreach (var grant in new[] {"system.health.read","admin.audit.read"})
            {
                var change=new AdminGrantChangeRequest(Guid.NewGuid(),fixture.SubjectB,grant,null,AdminGrantChangeKind.Grant,expiry);
                Assert.Equal(AdminGrantMutationResult.Applied,await engine.ExecuteAsync(change));
                Assert.Equal(AdminGrantMutationResult.Replayed,await engine.ExecuteAsync(change));
            }
            var admin=Context(fixture.SubjectB);
            var reader=new PostgresAdminPermissionReader(mfa,new HttpCurrentUser(admin),new OnboardingIdentity(admin),admin,config);
            Assert.True(await reader.HasPermissionAsync(fixture.SubjectB.ToString(),"system.health.read",null));
            Assert.True(await reader.HasPermissionAsync(fixture.SubjectB.ToString(),"admin.audit.read",null));
            Assert.False(await reader.HasPermissionAsync(fixture.SubjectB.ToString(),"admin.grant.issue",null));
            Assert.False(await reader.HasPermissionAsync(fixture.SubjectA.ToString(),"admin.grant.issue",null));
            Assert.Equal(2,await fixture.Scalar("SELECT count(*) FROM andril_identity.admin_permission_grants WHERE subject_id=@p0",fixture.SubjectB));
            Assert.Equal(3,await fixture.Scalar("SELECT count(*) FROM andril_identity.admin_permission_grant_audit"));
            await fixture.SetLifecycle(fixture.B,"Suspended");
            Assert.False(await reader.HasPermissionAsync(fixture.SubjectB.ToString(),"admin.audit.read",null));
        }
        finally
        {
            Environment.SetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar, previous);
        }
    }

    private static HttpContextAccessor Context(Guid subject)
    {
        var context=new DefaultHttpContext
        {
            User=new(new ClaimsIdentity(
                [new("sub",subject.ToString()),new("role","authenticated"),new("is_anonymous","false")],"ControlledFixture"))
        };
        context.Features.Set(new ConfirmedIdentityFeature(subject));
        return new HttpContextAccessor { HttpContext=context };
    }

    private sealed class ConfirmedMfa : IAdminCurrentMfaEvidenceReader
    {
        public Task<bool> HasCurrentMfaAsync(Guid subject,CancellationToken cancellationToken=default) =>
            Task.FromResult(subject != Guid.Empty);
    }
}
