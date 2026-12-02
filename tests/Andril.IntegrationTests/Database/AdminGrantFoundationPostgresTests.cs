using System.Security.Claims;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.DbContexts;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

/// <summary>Real disposable PostgreSQL verification only. No shared/production databases.
/// Uses the existing M2 local test opt-in and its verified account migration chain.
/// </summary>
public sealed class AdminGrantFoundationPostgresTests
{
    [LocalPostgresFact]
    public async Task GrantReadEnforcesModuleRevocationAccountStateAndAuditImmutability()
    {
        await WithDisposableDatabase(async connection =>
        {
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync();
            var subject = Guid.NewGuid();
            var account = Guid.NewGuid();
            var operatorSubject = Guid.NewGuid();
            var operatorAccount = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO andril_identity.accounts(id,supabase_user_id,created_at_utc,updated_at_utc)
                VALUES (@account,@subject,@now,@now),
                       (@operator_account,@operator_subject,@now,@now);
                INSERT INTO andril_identity.account_owner_states(account_id,state,revision,changed_at_utc)
                VALUES (@account,'Active',1,@now),(@operator_account,'Active',1,@now);
                """,db))
            {
                seed.Parameters.AddWithValue("account",account);
                seed.Parameters.AddWithValue("subject",subject);
                seed.Parameters.AddWithValue("operator_account",operatorAccount);
                seed.Parameters.AddWithValue("operator_subject",operatorSubject);
                seed.Parameters.AddWithValue("now",now);
                await seed.ExecuteNonQueryAsync();
            }

            async Task<bool> Allowed(string permission,string scope)
            {
                await using var cmd = new NpgsqlCommand(
                    "SELECT andril_identity.admin_permission_current(@subject,@permission,@scope)",db);
                cmd.Parameters.AddWithValue("subject",subject);
                cmd.Parameters.AddWithValue("permission",permission);
                cmd.Parameters.AddWithValue("scope",scope);
                return await cmd.ExecuteScalarAsync() is true;
            }
            Assert.False(await Allowed("moderation.case.read","hobbies"));

            await using (var grant = new NpgsqlCommand("""
                INSERT INTO andril_identity.admin_permission_grants(
                    subject_id,permission,module_scope,active,revision,
                    granted_at_utc,expires_at_utc,revoked_at_utc)
                VALUES (@subject,'moderation.case.read','hobbies',true,1,@now,@until,NULL)
                """,db))
            {
                grant.Parameters.AddWithValue("subject",subject);
                grant.Parameters.AddWithValue("now",now);
                grant.Parameters.AddWithValue("until",now.AddHours(1));
                await grant.ExecuteNonQueryAsync();
            }
            Assert.True(await Allowed("moderation.case.read","hobbies"));
            Assert.False(await Allowed("moderation.case.read","learning"));
            Assert.False(await Allowed("moderation.case.read","social"));
            Assert.False(await Allowed("moderation.case.write","hobbies"));

            var key=Guid.NewGuid();
            await using (var audit = new NpgsqlCommand("""
                INSERT INTO andril_identity.admin_permission_grant_audit(
                    request_key,subject_id,operator_subject_id,permission,module_scope,
                    operation,intent_hash,resulting_revision,recorded_at_utc)
                VALUES(@key,@subject,@operator,'moderation.case.read','hobbies',
                       'Grant',@hash,1,@now)
                """,db))
            {
                audit.Parameters.AddWithValue("key",key);
                audit.Parameters.AddWithValue("subject",subject);
                audit.Parameters.AddWithValue("operator",operatorSubject);
                audit.Parameters.AddWithValue("hash",new string('A',64));
                audit.Parameters.AddWithValue("now",now);
                await audit.ExecuteNonQueryAsync();
            }
            await using (var mutate = new NpgsqlCommand("""
                UPDATE andril_identity.admin_permission_grant_audit
                   SET operation = 'Revoke' WHERE request_key=@key
                """,db))
            {
                mutate.Parameters.AddWithValue("key",key);
                var error=await Assert.ThrowsAsync<PostgresException>(()=>mutate.ExecuteNonQueryAsync());
                Assert.Equal("55000",error.SqlState);
            }

            await using (var revoke = new NpgsqlCommand("""
                UPDATE andril_identity.admin_permission_grants
                   SET active=false,revoked_at_utc=@now,revision=revision+1
                 WHERE subject_id=@subject AND permission='moderation.case.read'
                   AND module_scope='hobbies'
                """,db))
            {
                revoke.Parameters.AddWithValue("subject",subject);
                revoke.Parameters.AddWithValue("now",now);
                await revoke.ExecuteNonQueryAsync();
            }
            Assert.False(await Allowed("moderation.case.read","hobbies"));
        });
    }

    [LocalPostgresFact]
    public async Task ExpiredAndSuspendedGrantsNeverAuthorizeModuleAccess()
    {
        await WithDisposableDatabase(async connection =>
        {
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync();
            var subject = Guid.NewGuid();
            var account = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO andril_identity.accounts(id,supabase_user_id,created_at_utc,updated_at_utc)
                VALUES (@account,@subject,@now,@now);
                INSERT INTO andril_identity.account_owner_states(account_id,state,revision,changed_at_utc)
                VALUES (@account,'Active',1,@now);
                INSERT INTO andril_identity.admin_permission_grants(
                  subject_id,permission,module_scope,active,revision,granted_at_utc,expires_at_utc,revoked_at_utc)
                VALUES (@subject,'moderation.case.read','hobbies',true,1,@past,@expiry,NULL);
                """, db))
            {
                seed.Parameters.AddWithValue("account", account);
                seed.Parameters.AddWithValue("subject", subject);
                seed.Parameters.AddWithValue("now", now);
                seed.Parameters.AddWithValue("past", now.AddDays(-2));
                seed.Parameters.AddWithValue("expiry", now.AddDays(-1));
                await seed.ExecuteNonQueryAsync();
            }

            async Task<bool> Read(string permission, string scope)
            {
                await using var query = new NpgsqlCommand(
                    "SELECT andril_identity.admin_permission_current(@subject,@permission,@scope)", db);
                query.Parameters.AddWithValue("subject", subject);
                query.Parameters.AddWithValue("permission", permission);
                query.Parameters.AddWithValue("scope", scope);
                return await query.ExecuteScalarAsync() is true;
            }

            Assert.False(await Read("moderation.case.read", "hobbies"));
            await using (var renewal = new NpgsqlCommand("""
                UPDATE andril_identity.admin_permission_grants
                SET expires_at_utc=@expiry,revision=revision+1
                WHERE subject_id=@subject AND module_scope='hobbies'
                """, db))
            {
                renewal.Parameters.AddWithValue("expiry", now.AddDays(1));
                renewal.Parameters.AddWithValue("subject", subject);
                Assert.Equal(1, await renewal.ExecuteNonQueryAsync());
            }
            Assert.True(await Read("moderation.case.read", "hobbies"));
            Assert.False(await Read("moderation.case.read", "learning"));
            Assert.False(await Read("moderation.case.read", "social"));
            Assert.False(await Read("moderation.case.read", ""));

            await using (var suspend = new NpgsqlCommand("""
                UPDATE andril_identity.account_owner_states
                SET state='Suspended',revision=revision+1,changed_at_utc=@changed
                WHERE account_id=@account
                """, db))
            {
                suspend.Parameters.AddWithValue("account", account);
                suspend.Parameters.AddWithValue("changed", now.AddSeconds(1));
                Assert.Equal(1, await suspend.ExecuteNonQueryAsync());
            }
            Assert.False(await Read("moderation.case.read", "hobbies"));
        });
    }

    [LocalPostgresFact]
    public async Task DuplicateAuditKeyCannotOverwriteAndFailedTransactionLeavesNoGrant()
    {
        await WithDisposableDatabase(async connection =>
        {
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync();
            var subject = Guid.NewGuid();
            var account = Guid.NewGuid();
            var operatorSubject = Guid.NewGuid();
            var operatorAccount = Guid.NewGuid();
            var requestKey = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO andril_identity.accounts(id,supabase_user_id,created_at_utc,updated_at_utc)
                VALUES (@account,@subject,@now,@now),
                       (@operatorAccount,@operatorSubject,@now,@now);
                INSERT INTO andril_identity.account_owner_states(account_id,state,revision,changed_at_utc)
                VALUES (@account,'Active',1,@now),(@operatorAccount,'Active',1,@now);
                """, db))
            {
                seed.Parameters.AddWithValue("account", account);
                seed.Parameters.AddWithValue("subject", subject);
                seed.Parameters.AddWithValue("operatorAccount", operatorAccount);
                seed.Parameters.AddWithValue("operatorSubject", operatorSubject);
                seed.Parameters.AddWithValue("now", now);
                await seed.ExecuteNonQueryAsync();
            }

            await using (var tx = await db.BeginTransactionAsync())
            {
                await using var grant = new NpgsqlCommand("""
                    INSERT INTO andril_identity.admin_permission_grants(
                      subject_id,permission,module_scope,active,revision,granted_at_utc,expires_at_utc,revoked_at_utc)
                    VALUES (@subject,'moderation.case.read','hobbies',true,1,@now,@expiry,NULL)
                    """, db, tx);
                grant.Parameters.AddWithValue("subject", subject);
                grant.Parameters.AddWithValue("now", now);
                grant.Parameters.AddWithValue("expiry", now.AddHours(1));
                Assert.Equal(1, await grant.ExecuteNonQueryAsync());
                await tx.RollbackAsync();
            }

            await using (var missing = new NpgsqlCommand("""
                SELECT COUNT(*) FROM andril_identity.admin_permission_grants
                WHERE subject_id=@subject
                """, db))
            {
                missing.Parameters.AddWithValue("subject", subject);
                Assert.Equal(0L, Convert.ToInt64(await missing.ExecuteScalarAsync()));
            }

            await using (var seedGrant = new NpgsqlCommand("""
                INSERT INTO andril_identity.admin_permission_grants(
                  subject_id,permission,module_scope,active,revision,granted_at_utc,expires_at_utc,revoked_at_utc)
                VALUES (@subject,'moderation.case.read','hobbies',true,1,@now,@expiry,NULL)
                """, db))
            {
                seedGrant.Parameters.AddWithValue("subject", subject);
                seedGrant.Parameters.AddWithValue("now", now);
                seedGrant.Parameters.AddWithValue("expiry", now.AddHours(1));
                await seedGrant.ExecuteNonQueryAsync();
            }

            async Task InsertAudit(string hash)
            {
                await using var audit = new NpgsqlCommand("""
                    INSERT INTO andril_identity.admin_permission_grant_audit(
                      request_key,subject_id,operator_subject_id,permission,module_scope,
                      operation,intent_hash,resulting_revision,recorded_at_utc)
                    VALUES(@key,@subject,@operator,'moderation.case.read','hobbies',
                      'Grant',@hash,1,@now)
                    """, db);
                audit.Parameters.AddWithValue("key", requestKey);
                audit.Parameters.AddWithValue("subject", subject);
                audit.Parameters.AddWithValue("operator", operatorSubject);
                audit.Parameters.AddWithValue("hash", hash);
                audit.Parameters.AddWithValue("now", now);
                await audit.ExecuteNonQueryAsync();
            }
            await InsertAudit(new string('A', 64));
            var duplicate = await Assert.ThrowsAsync<PostgresException>(
                () => InsertAudit(new string('B', 64)));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
            await using var read = new NpgsqlCommand(
                "SELECT intent_hash FROM andril_identity.admin_permission_grant_audit WHERE request_key=@key", db);
            read.Parameters.AddWithValue("key", requestKey);
            Assert.Equal(new string('A', 64), await read.ExecuteScalarAsync());
        });
    }

    [LocalPostgresFact]
    public async Task RestrictedRole_AdminBootstrapGrantLifecycleMfaReaderAndAudit_WorkEndToEndAndDenySelfOrUnauthenticated()
    {
        await WithDisposableDatabase(async ownerConn =>
        {
            var operatorSubject = Guid.NewGuid();
            var operatorAccount = Guid.NewGuid();
            var targetSubject = Guid.NewGuid();
            var targetAccount = Guid.NewGuid();
            var roleName = "andril_admin_rt_" + Guid.NewGuid().ToString("N")[..12];
            var rolePassword = "Rt_" + Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;

            await using (var setup = new NpgsqlConnection(ownerConn))
            {
                await setup.OpenAsync();
                await using var cmd = new NpgsqlCommand($"""
                    INSERT INTO andril_identity.accounts(id, supabase_user_id, created_at_utc, updated_at_utc)
                    VALUES (@opAcc, @opSub, @now, @now),
                           (@tgtAcc, @tgtSub, @now, @now);
                    INSERT INTO andril_identity.account_owner_states(account_id, state, revision, changed_at_utc)
                    VALUES (@opAcc, 'Active', 1, @now),
                           (@tgtAcc, 'Active', 1, @now);

                    CREATE ROLE "{roleName}" LOGIN PASSWORD '{rolePassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                    GRANT USAGE ON SCHEMA andril_identity TO "{roleName}";
                    GRANT EXECUTE ON FUNCTION andril_identity.admin_permission_current(uuid, text, text) TO "{roleName}";
                    GRANT EXECUTE ON FUNCTION andril_identity.admin_apply_grant_change(uuid, uuid, uuid, text, text, text, text, timestamptz, timestamptz) TO "{roleName}";
                    GRANT EXECUTE ON FUNCTION andril_identity.admin_bootstrap_first_operator(uuid, uuid, text, timestamptz, timestamptz) TO "{roleName}";
                    GRANT EXECUTE ON FUNCTION andril_identity.admin_list_grant_audit(uuid, integer) TO "{roleName}";
                    """, setup);
                cmd.Parameters.AddWithValue("opAcc", operatorAccount);
                cmd.Parameters.AddWithValue("opSub", operatorSubject);
                cmd.Parameters.AddWithValue("tgtAcc", targetAccount);
                cmd.Parameters.AddWithValue("tgtSub", targetSubject);
                cmd.Parameters.AddWithValue("now", now);
                await cmd.ExecuteNonQueryAsync();
            }

            var restrictedBuilder = new NpgsqlConnectionStringBuilder(ownerConn)
            {
                Username = roleName,
                Password = rolePassword,
                Pooling = false
            };

            // Restricted role must NEVER be allowed direct table access on admin tables:
            await using (var directCheck = new NpgsqlConnection(restrictedBuilder.ConnectionString))
            {
                await directCheck.OpenAsync();
                await using var badCmd = new NpgsqlCommand("SELECT COUNT(*) FROM andril_identity.admin_permission_grants", directCheck);
                var pgEx = await Assert.ThrowsAsync<PostgresException>(() => badCmd.ExecuteScalarAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, pgEx.SqlState);
            }

            // One-time bootstrap using restricted role + master secret:
            var previousSecret = Environment.GetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar);
            Environment.SetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar, new string('S', 36));
            try
            {
                var bootstrapKey = Guid.NewGuid();
                var bootstrapResult = await AdminBootstrapService.BootstrapFirstOperatorAsync(
                    restrictedBuilder.ConnectionString,
                    bootstrapKey,
                    operatorSubject,
                    now.AddDays(2));
                Assert.Equal(AdminGrantMutationResult.Applied, bootstrapResult);

                // Same key is idempotently replayed; different operator bootstrap is rejected Conflict:
                Assert.Equal(AdminGrantMutationResult.Replayed, await AdminBootstrapService.BootstrapFirstOperatorAsync(
                    restrictedBuilder.ConnectionString,
                    bootstrapKey,
                    operatorSubject,
                    now.AddDays(2)));
                Assert.Equal(AdminGrantMutationResult.Conflict, await AdminBootstrapService.BootstrapFirstOperatorAsync(
                    restrictedBuilder.ConnectionString,
                    Guid.NewGuid(),
                    targetSubject,
                    now.AddDays(2)));
            }
            finally
            {
                Environment.SetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar, previousSecret);
            }

            // Set up operator session with verified MFA and execute AdminGrantLifecycle + PostgresAdminPermissionReader under restricted role:
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:AndrilAccounts"] = restrictedBuilder.ConnectionString
                })
                .Build();

            var opHttp = CreateConfirmedHttpAccessor(operatorSubject);
            var opCurrent = new StubCurrentUser(operatorSubject);
            var opIdentity = new StubOnboardingIdentity(operatorSubject);
            var opMfa = new StubMfaReader(operatorSubject, allow: true);
            var mutationAuthority = new PostgresAdminGrantMutationAuthority(opMfa, opCurrent, opIdentity, opHttp, config);
            var lifecycle = new AdminGrantLifecycle(opCurrent, opIdentity, opHttp, opMfa, mutationAuthority, config, TimeProvider.System);

            // Unapproved permission string and self-grant are strictly denied:
            Assert.Equal(AdminGrantMutationResult.Denied, await lifecycle.ExecuteAsync(
                new AdminGrantChangeRequest(Guid.NewGuid(), targetSubject, "unapproved.custom.perm", "hobbies", AdminGrantChangeKind.Grant, now.AddHours(2))));
            Assert.Equal(AdminGrantMutationResult.Denied, await lifecycle.ExecuteAsync(
                new AdminGrantChangeRequest(Guid.NewGuid(), operatorSubject, "hobbies.map.moderation", "hobbies", AdminGrantChangeKind.Grant, now.AddHours(2))));

            // Valid global grant (operator bootstrapped with global '' scope) applied, replayed, conflict-checked:
            var auditGrantKey = Guid.NewGuid();
            var globalReq = new AdminGrantChangeRequest(auditGrantKey, targetSubject, "admin.audit.read", null, AdminGrantChangeKind.Grant, now.AddHours(4));
            Assert.Equal(AdminGrantMutationResult.Applied, await lifecycle.ExecuteAsync(globalReq));
            Assert.Equal(AdminGrantMutationResult.Replayed, await lifecycle.ExecuteAsync(globalReq));
            Assert.Equal(AdminGrantMutationResult.Conflict, await lifecycle.ExecuteAsync(globalReq with { Permission = "users.standing.read" }));

            // Seed explicit Hobbies grant/revoke operator scope to verify exact module isolation:
            await using (var setupModuleOp = new NpgsqlConnection(ownerConn))
            {
                await setupModuleOp.OpenAsync();
                await using var modCmd = new NpgsqlCommand("""
                    INSERT INTO andril_identity.admin_permission_grants(
                        subject_id, permission, module_scope, active, revision, granted_at_utc, expires_at_utc, revoked_at_utc)
                    VALUES (@opSub, 'admin.grant.issue', 'hobbies', true, 1, @now, @expiry, NULL),
                           (@opSub, 'admin.grant.revoke', 'hobbies', true, 1, @now, @expiry, NULL)
                    ON CONFLICT (subject_id, permission, module_scope) DO NOTHING;
                    """, setupModuleOp);
                modCmd.Parameters.AddWithValue("opSub", operatorSubject);
                modCmd.Parameters.AddWithValue("now", now);
                modCmd.Parameters.AddWithValue("expiry", now.AddHours(4));
                await modCmd.ExecuteNonQueryAsync();
            }

            // Valid scoped grant applied and verified under exact module + MFA:
            var hobbiesReq = new AdminGrantChangeRequest(Guid.NewGuid(), targetSubject, "hobbies.map.moderation", "hobbies", AdminGrantChangeKind.Grant, now.AddHours(4));
            Assert.Equal(AdminGrantMutationResult.Applied, await lifecycle.ExecuteAsync(hobbiesReq));

            // Target PostgresAdminPermissionReader checks exact scope + MFA requirement:
            var tgtHttp = CreateConfirmedHttpAccessor(targetSubject);
            var tgtCurrent = new StubCurrentUser(targetSubject);
            var tgtIdentity = new StubOnboardingIdentity(targetSubject);
            var tgtMfaAllow = new StubMfaReader(targetSubject, allow: true);
            var tgtMfaDeny = new StubMfaReader(targetSubject, allow: false);

            var readerAllowed = new PostgresAdminPermissionReader(tgtMfaAllow, tgtCurrent, tgtIdentity, tgtHttp, config);
            var readerNoMfa = new PostgresAdminPermissionReader(tgtMfaDeny, tgtCurrent, tgtIdentity, tgtHttp, config);

            Assert.True(await readerAllowed.HasPermissionAsync(targetSubject.ToString("D"), "admin.audit.read", null));
            Assert.True(await readerAllowed.HasPermissionAsync(targetSubject.ToString("D"), "hobbies.map.moderation", "hobbies"));
            Assert.False(await readerAllowed.HasPermissionAsync(targetSubject.ToString("D"), "hobbies.map.moderation", "social"));
            Assert.False(await readerNoMfa.HasPermissionAsync(targetSubject.ToString("D"), "hobbies.map.moderation", "hobbies"));

            // Operator lacks global admin.grant.revoke (global revoke denied) while holding hobbies admin.grant.revoke (hobbies revoke applied):
            Assert.Equal(AdminGrantMutationResult.Denied, await lifecycle.ExecuteAsync(
                new AdminGrantChangeRequest(Guid.NewGuid(), targetSubject, "admin.audit.read", null, AdminGrantChangeKind.Revoke, null)));
            await using (var chk = new NpgsqlConnection(restrictedBuilder.ConnectionString))
            {
                await chk.OpenAsync();
                await using var chkCmd = new NpgsqlCommand(
                    "SELECT andril_identity.admin_permission_current(@s, 'admin.grant.revoke', 'hobbies')", chk);
                chkCmd.Parameters.AddWithValue("s", operatorSubject);
                var fnAllowed = await chkCmd.ExecuteScalarAsync() is true;
                if (!fnAllowed)
                {
                    await using var owner = new NpgsqlConnection(ownerConn);
                    await owner.OpenAsync();
                    await using var rowCmd = new NpgsqlCommand(
                        "SELECT string_agg(permission || ':' || module_scope || ':' || active::text, ',') FROM andril_identity.admin_permission_grants WHERE subject_id=@s", owner);
                    rowCmd.Parameters.AddWithValue("s", operatorSubject);
                    var rows = (await rowCmd.ExecuteScalarAsync())?.ToString();
                    Assert.Fail($"admin_permission_current(revoke, hobbies)=false; op rows=[{rows}]");
                }
            }
            var canRevoke = await mutationAuthority.CanMutateAsync(operatorSubject, "admin.grant.revoke", "hobbies");
            Assert.True(canRevoke, $"CanMutateAsync returned false despite admin_permission_current=true; approved={ApprovedAdminPermissions.IsApproved("admin.grant.revoke", "hobbies")}, mfa={await opMfa.HasCurrentMfaAsync(operatorSubject)}, subMatch={VerifiedUserSubject.GetId(opHttp.HttpContext?.User) == operatorSubject}, curMatch={opCurrent.UserId == operatorSubject}, confMatch={opIdentity.IsConfirmedFor(operatorSubject)}");
            var revokeResult = await lifecycle.ExecuteAsync(
                new AdminGrantChangeRequest(Guid.NewGuid(), targetSubject, "hobbies.map.moderation", "hobbies", AdminGrantChangeKind.Revoke, null));
            if (revokeResult != AdminGrantMutationResult.Applied)
            {
                await using var dbg = new NpgsqlConnection(restrictedBuilder.ConnectionString);
                await dbg.OpenAsync();
                await using var dbgCmd = new NpgsqlCommand("""
                    SELECT outcome FROM andril_identity.admin_apply_grant_change(
                        @k, @op, @tgt, 'hobbies.map.moderation', 'hobbies', 'Revoke', @h, CURRENT_TIMESTAMP, NULL)
                    """, dbg);
                dbgCmd.Parameters.AddWithValue("k", Guid.NewGuid());
                dbgCmd.Parameters.AddWithValue("op", operatorSubject);
                dbgCmd.Parameters.AddWithValue("tgt", targetSubject);
                dbgCmd.Parameters.AddWithValue("h", new string('B', 64));
                var rawOutcome = (await dbgCmd.ExecuteScalarAsync())?.ToString();
                Assert.Fail($"Expected Applied on hobbies revoke, got {revokeResult}; direct SQL outcome={rawOutcome}");
            }
            Assert.False(await readerAllowed.HasPermissionAsync(targetSubject.ToString("D"), "hobbies.map.moderation", "hobbies"));
        });
    }

    private static IHttpContextAccessor CreateConfirmedHttpAccessor(Guid subject)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new("sub", subject.ToString("D")),
                new("role", "authenticated"),
                new("is_anonymous", "false")
            ], "Bearer"))
        };
        return new HttpContextAccessor { HttpContext = context };
    }

    private sealed class StubCurrentUser(Guid subject) : ICurrentUser
    {
        public bool IsAuthenticated => subject != Guid.Empty;
        public Guid? UserId => subject;
        public string? Email => "admin@example.test";
        public string? Role => "authenticated";
    }

    private sealed class StubOnboardingIdentity(Guid confirmedSubject) : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid subject) => subject == confirmedSubject;
    }

    private sealed class StubMfaReader(Guid allowedSubject, bool allow) : IAdminCurrentMfaEvidenceReader
    {
        public Task<bool> HasCurrentMfaAsync(Guid verifiedSubject, CancellationToken cancellationToken = default) =>
            Task.FromResult(allow && verifiedSubject == allowedSubject);
    }

    [Fact]
    public async Task RejectsNonLoopbackAndNonDisposableConnectionTargets()
    {
        foreach (var valid in new[]
        {
            "Host=127.0.0.1;Port=5432;Database=postgres;Username=postgres",
            "Host=localhost;Port=54320;Database=postgres;Username=postgres",
            "Host=::1;Port=5432;Database=postgres;Username=postgres"
        })
        {
            var builder = ValidateLoopbackMaintenanceConnection(valid);
            Assert.False(builder.Pooling);
            Assert.False(builder.IncludeErrorDetail);
        }

        foreach (var unsafeTarget in new[]
        {
            null,
            "",
            "Host=db.example.invalid;Port=5432;Database=postgres;Username=postgres",
            "Host=172.17.0.2;Port=5432;Database=postgres;Username=postgres",
            "Host=127.0.0.1;Port=5432;Database=andril_prod;Username=postgres",
            "Host=127.0.0.1;Port=5432;Database=postgres"
        })
        {
            Assert.Throws<InvalidOperationException>(() => ValidateLoopbackMaintenanceConnection(unsafeTarget));
        }

        await Assert.ThrowsAsync<ArgumentException>(() => DisposablePostgresCleanup.DrainAndDropAsync(
            "Host=127.0.0.1;Port=5432;Database=postgres;Username=postgres",
            "andril_m6_admin_test_unexpected"));
    }

    internal static NpgsqlConnectionStringBuilder ValidateLoopbackMaintenanceConnection(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("Explicit M2 disposable PostgreSQL is required.");
        var settings = new NpgsqlConnectionStringBuilder(raw);
        if (settings.Host is not ("127.0.0.1" or "localhost" or "::1") ||
            settings.Database != "postgres" ||
            string.IsNullOrWhiteSpace(settings.Username))
            throw new InvalidOperationException("Only loopback postgres maintenance database is allowed.");
        settings.Pooling = false;
        settings.IncludeErrorDetail = false;
        return settings;
    }

    private static async Task WithDisposableDatabase(Func<string,Task> body)
    {
        var settings = ValidateLoopbackMaintenanceConnection(Environment.GetEnvironmentVariable("ANDRIL_M2_TEST_POSTGRES"));
        var adminConnection = settings.ConnectionString;
        var dbname = "andril_m2_test_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(adminConnection))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{dbname}\" TEMPLATE template0", admin);
            await create.ExecuteNonQueryAsync();
        }
        try
        {
            settings.Database = dbname;
            var conn = settings.ConnectionString;
            await using (var ctx = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>()
                .UseNpgsql(conn, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity")).Options))
                await ctx.Database.MigrateAsync();
            await body(conn);
        }
        finally
        {
            await DisposablePostgresCleanup.DrainAndDropAsync(adminConnection, dbname);
        }
    }
}
