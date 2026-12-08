using System.Security.Claims;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Andril.API.Extensions;

/// <summary>
/// Opt-in runtime composition and HTTP endpoints for canonical Admin grant lifecycle,
/// audit log inspection, and current-session MFA authorization (`B04-T02..T05`).
/// Preserves `DenyAllAdminPermissionReader` defaults unless `Admin:Runtime:Enabled` is explicitly true
/// alongside a restricted database role and Accounts connection string.
/// </summary>
public static class AdminRuntimeExtensions
{
    public const string GrantAuditPolicy = "AdminGrantAuditRead";
    public const string UsersStandingPolicy = "AdminUsersStandingRead";
    public const string SystemHealthPolicy = "AdminSystemHealthRead";

    public static IServiceCollection AddVerifiedAdminRuntime(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Admin:Runtime:Enabled"))
            return services;

        var accountsConnection = configuration.GetConnectionString("AndrilAccounts");
        if (!IsSafeConnectionString(accountsConnection))
            throw new InvalidOperationException("Admin runtime requires a safe loopback or VerifyFull ConnectionStrings:AndrilAccounts.");

        var runtimeRole = configuration["Admin:Runtime:RuntimeRole"];
        if (string.IsNullOrWhiteSpace(runtimeRole))
            throw new InvalidOperationException("Admin runtime requires an explicit restricted database role in Admin:Runtime:RuntimeRole.");

        services.AddSingleton(new AdminRuntimeOptions(accountsConnection!, runtimeRole.Trim(), isDevelopment));
        services.AddHostedService<AdminRuntimePrivilegeCheck>();
        services.AddHttpContextAccessor();
        services.AddHttpClient("AndrilAdminSupabaseMfa", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        });
        services.TryAddScoped<ISupabaseMfaFactorVerifier>(sp =>
            new HttpSupabaseMfaFactorVerifier(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("AndrilAdminSupabaseMfa"),
                sp.GetRequiredService<IConfiguration>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System,
                sp.GetService<IWebHostEnvironment>(),
                isDevelopment));

        services.TryAddScoped<IAdminProviderSessionValidator>(sp =>
            new BridgeAdminProviderSessionValidator(
                sp.GetService<TimeProvider>() ?? TimeProvider.System,
                sp.GetService<IProviderCurrentSessionReader>(),
                (subject, session, ct) => AccountSessionRuntimeExtensions.IsOwnedSessionActiveAsync(sp, subject, session, ct)));
        services.Replace(ServiceDescriptor.Scoped<IAdminCurrentMfaEvidenceReader, SupabaseCurrentMfaEvidenceReader>());
        services.Replace(ServiceDescriptor.Scoped<IAdminGrantMutationAuthority, PostgresAdminGrantMutationAuthority>());
        services.Replace(ServiceDescriptor.Scoped<IAdminPermissionReader, PostgresAdminPermissionReader>());
        services.TryAddScoped<AdminGrantLifecycle>();

        services.AddAuthorization(options =>
        {
            AdminPermissionPolicyRegistration.AddAccountWidePolicy(options, GrantAuditPolicy, "admin.audit.read");
            AdminPermissionPolicyRegistration.AddAccountWidePolicy(options, UsersStandingPolicy, "users.standing.read");
            AdminPermissionPolicyRegistration.AddAccountWidePolicy(options, SystemHealthPolicy, "system.health.read");
        });

        return services;
    }

    public static WebApplication MapVerifiedAdminRuntime(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<AdminRuntimeOptions>() is null)
            return app;

        var group = app.MapGroup("/api/v1/admin/access-control")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired());

        group.MapPost("/grants", async (
            AdminGrantHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            AdminGrantLifecycle lifecycle,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } actor ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != actor ||
                !onboardingIdentity.IsConfirmedFor(actor))
            {
                return Results.Unauthorized();
            }

            if (request is null || request.ExpiresAtUtc is null)
                return Results.BadRequest(new { error = "invalid_admin_grant_request" });

            var outcome = await lifecycle.ExecuteAsync(
                new AdminGrantChangeRequest(
                    request.RequestKey,
                    request.TargetSubject,
                    request.Permission,
                    NormalizeScope(request.ModuleScope),
                    AdminGrantChangeKind.Grant,
                    request.ExpiresAtUtc),
                cancellationToken);

            return MapMutationOutcome(outcome);
        });

        group.MapPost("/revocations", async (
            AdminRevokeHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            AdminGrantLifecycle lifecycle,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } actor ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != actor ||
                !onboardingIdentity.IsConfirmedFor(actor))
            {
                return Results.Unauthorized();
            }

            if (request is null)
                return Results.BadRequest(new { error = "invalid_admin_revoke_request" });

            var outcome = await lifecycle.ExecuteAsync(
                new AdminGrantChangeRequest(
                    request.RequestKey,
                    request.TargetSubject,
                    request.Permission,
                    NormalizeScope(request.ModuleScope),
                    AdminGrantChangeKind.Revoke,
                    null),
                cancellationToken);

            return MapMutationOutcome(outcome);
        });

        group.MapGet("/me/permissions", async (
            string permission,
            string? moduleScope,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAdminPermissionReader permissions,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } actor ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != actor ||
                !onboardingIdentity.IsConfirmedFor(actor))
            {
                return Results.Unauthorized();
            }

            var scope = NormalizeScope(moduleScope);
            if (!ApprovedAdminPermissions.IsApproved(permission, scope))
                return Results.BadRequest(new { error = "unapproved_admin_permission" });

            var allowed = await permissions.HasPermissionAsync(actor.ToString("D"), permission, scope, cancellationToken);
            if (VerifiedUserSubject.GetId(httpContext.User) != actor ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != actor ||
                !onboardingIdentity.IsConfirmedFor(actor))
            {
                return Results.Unauthorized();
            }

            return Results.Ok(new { permission, moduleScope = scope, allowed });
        });

        group.MapGet("/audit", async (
            int? limit,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAuthorizationService authorization,
            IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } actor ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != actor ||
                !onboardingIdentity.IsConfirmedFor(actor))
            {
                return Results.Unauthorized();
            }

            var auth = await authorization.AuthorizeAsync(httpContext.User, null, GrantAuditPolicy);
            if (!auth.Succeeded)
                return Results.Forbid();

            var connStr = configuration.GetConnectionString("AndrilAccounts");
            if (!IsSafeConnectionString(connStr))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr!)
            {
                IncludeErrorDetail = false,
                PersistSecurityInfo = false
            }.ConnectionString);
            await conn.OpenAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);
            await AdminRuntimeDatabaseRole.BindAsync(conn, tx, configuration, cancellationToken);

            await using var cmd = new NpgsqlCommand("""
                SELECT request_key, subject_id, operator_subject_id, permission,
                       module_scope, operation, intent_hash, resulting_revision, recorded_at_utc
                  FROM andril_identity.admin_list_grant_audit(@operator, @limit)
                """, conn, tx);
            cmd.Parameters.AddWithValue("operator", actor);
            cmd.Parameters.AddWithValue("limit", Math.Clamp(limit ?? 50, 1, 100));

            var entries = new List<AdminGrantAuditEntryDto>();
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    entries.Add(new AdminGrantAuditEntryDto(
                        reader.GetGuid(0),
                        reader.GetGuid(1),
                        reader.GetGuid(2),
                        reader.GetString(3),
                        string.IsNullOrEmpty(reader.GetString(4)) ? null : reader.GetString(4),
                        reader.GetString(5),
                        reader.GetString(6),
                        reader.GetInt64(7),
                        reader.GetFieldValue<DateTimeOffset>(8)));
                }
            }

            // Re-verify authorization after async I/O before releasing response.
            await tx.RollbackAsync(cancellationToken);
            var postAuth = await authorization.AuthorizeAsync(httpContext.User, null, GrantAuditPolicy);
            if (!postAuth.Succeeded ||
                VerifiedUserSubject.GetId(httpContext.User) != actor ||
                currentUser.UserId != actor ||
                !onboardingIdentity.IsConfirmedFor(actor))
            {
                return Results.Forbid();
            }

            return Results.Ok(new { entries });
        }).RequireAuthorization(GrantAuditPolicy);

        var usersGroup = app.MapGroup("/api/v1/admin/users")
            .RequireAuthorization(UsersStandingPolicy)
            .WithMetadata(new ConfirmedIdentityRequired());

        usersGroup.MapGet("/{accountId:guid}/standing", async (
            Guid accountId,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAuthorizationService authorization,
            IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } actor ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != actor ||
                !onboardingIdentity.IsConfirmedFor(actor))
            {
                return Results.Unauthorized();
            }

            if (accountId == Guid.Empty)
                return Results.BadRequest(new { error = "invalid_account_id" });

            var auth = await authorization.AuthorizeAsync(httpContext.User, null, UsersStandingPolicy);
            if (!auth.Succeeded)
                return Results.Forbid();

            var connStr = configuration.GetConnectionString("AndrilAccounts");
            if (!IsSafeConnectionString(connStr))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr!)
            {
                IncludeErrorDetail = false,
                PersistSecurityInfo = false
            }.ConnectionString);
            await conn.OpenAsync(cancellationToken);

            await using var cmd = new NpgsqlCommand("""
                SELECT account_id, owner_state, owner_revision, owner_changed_at_utc,
                       module, module_state, module_revision
                  FROM andril_identity.admin_read_user_standing(@operator, @account)
                """, conn);
            cmd.Parameters.AddWithValue("operator", actor);
            cmd.Parameters.AddWithValue("account", accountId);

            Guid? resolvedId = null;
            string? ownerState = null;
            long ownerRevision = 0;
            DateTimeOffset? changedAt = null;
            var modules = new List<AdminModuleStandingDto>();

            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    resolvedId ??= reader.GetGuid(0);
                    ownerState ??= reader.GetString(1);
                    ownerRevision = reader.GetInt64(2);
                    if (!reader.IsDBNull(3))
                        changedAt ??= reader.GetFieldValue<DateTimeOffset>(3);
                    if (!reader.IsDBNull(4) && !reader.IsDBNull(5))
                        modules.Add(new AdminModuleStandingDto(reader.GetString(4), reader.GetString(5), reader.GetInt64(6)));
                }
            }

            var postAuth = await authorization.AuthorizeAsync(httpContext.User, null, UsersStandingPolicy);
            if (!postAuth.Succeeded ||
                VerifiedUserSubject.GetId(httpContext.User) != actor ||
                currentUser.UserId != actor ||
                !onboardingIdentity.IsConfirmedFor(actor))
            {
                return Results.Forbid();
            }

            return resolvedId is null
                ? Results.NotFound(new { error = "account_not_found" })
                : Results.Ok(new AdminUserStandingDto(resolvedId.Value, ownerState!, ownerRevision, changedAt, modules));
        });

        app.MapGet("/api/v1/admin/system/health", async (
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAuthorizationService authorization,
            TimeProvider clock,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } actor ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != actor ||
                !onboardingIdentity.IsConfirmedFor(actor))
            {
                return Results.Unauthorized();
            }

            var auth = await authorization.AuthorizeAsync(httpContext.User, null, SystemHealthPolicy);
            if (!auth.Succeeded)
                return Results.Forbid();

            var postAuth = await authorization.AuthorizeAsync(httpContext.User, null, SystemHealthPolicy);
            if (!postAuth.Succeeded ||
                VerifiedUserSubject.GetId(httpContext.User) != actor ||
                currentUser.UserId != actor ||
                !onboardingIdentity.IsConfirmedFor(actor))
            {
                return Results.Forbid();
            }

            return Results.Ok(new
            {
                status = "ready",
                checkedAtUtc = clock.GetUtcNow(),
                modules = new[] { AdminModuleScope.Learning, AdminModuleScope.Hobbies, AdminModuleScope.Social }
            });
        }).RequireAuthorization(SystemHealthPolicy).WithMetadata(new ConfirmedIdentityRequired());

        return app;
    }

    private static string? NormalizeScope(string? scope) =>
        string.IsNullOrWhiteSpace(scope) ? null : scope;

    private static IResult MapMutationOutcome(AdminGrantMutationResult outcome) => outcome switch
    {
        AdminGrantMutationResult.Applied or AdminGrantMutationResult.Replayed => Results.Ok(new { outcome = outcome.ToString() }),
        AdminGrantMutationResult.Conflict => Results.Conflict(new { error = "admin_grant_conflict" }),
        AdminGrantMutationResult.Unavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        _ => Results.Forbid()
    };

    private static bool IsSafeConnectionString(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
            return false;

        try
        {
            var settings = new NpgsqlConnectionStringBuilder(source);
            return !string.IsNullOrWhiteSpace(settings.Host) &&
                !string.IsNullOrWhiteSpace(settings.Database) &&
                !string.IsNullOrWhiteSpace(settings.Username) &&
                (settings.Host is "127.0.0.1" or "localhost" or "::1" || settings.SslMode == SslMode.VerifyFull);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public sealed record AdminGrantHttpRequest(
        Guid RequestKey,
        Guid TargetSubject,
        string Permission,
        string? ModuleScope,
        DateTimeOffset? ExpiresAtUtc);

    public sealed record AdminRevokeHttpRequest(
        Guid RequestKey,
        Guid TargetSubject,
        string Permission,
        string? ModuleScope);

    public sealed record AdminGrantAuditEntryDto(
        Guid RequestKey,
        Guid SubjectId,
        Guid OperatorSubjectId,
        string Permission,
        string? ModuleScope,
        string Operation,
        string IntentHash,
        long ResultingRevision,
        DateTimeOffset RecordedAtUtc);

    public sealed record AdminModuleStandingDto(string Module, string State, long Revision);

    public sealed record AdminUserStandingDto(
        Guid AccountId,
        string OwnerState,
        long OwnerRevision,
        DateTimeOffset? ChangedAtUtc,
        IReadOnlyList<AdminModuleStandingDto> Modules);

    private sealed record AdminRuntimeOptions(string ConnectionString, string Role, bool IsDevelopment);

    private sealed class AdminRuntimePrivilegeCheck(AdminRuntimeOptions options) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            var settings = new NpgsqlConnectionStringBuilder(options.ConnectionString)
            {
                IncludeErrorDetail = false,
                PersistSecurityInfo = false,
                Pooling = false
            };

            await using var conn = new NpgsqlConnection(settings.ConnectionString);
            await conn.OpenAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);

            await using (var setRole = new NpgsqlCommand("SELECT set_config('role', @role, true)", conn, tx))
            {
                setRole.Parameters.AddWithValue("role", options.Role);
                await setRole.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var check = new NpgsqlCommand("""
                SELECT NOT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_roles
                    WHERE rolname = current_user
                      AND (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole))
                AND NOT EXISTS (
                    SELECT 1 FROM unnest(ARRAY[
                        'andril_identity.admin_permission_current(uuid,text,text)',
                        'andril_identity.admin_apply_grant_change(uuid,uuid,uuid,text,text,text,text,timestamp with time zone,timestamp with time zone)',
                        'andril_identity.admin_list_grant_audit(uuid,integer)',
                        'andril_identity.admin_read_user_standing(uuid,uuid)'
                    ]) AS req(signature)
                    WHERE NOT coalesce(has_function_privilege(to_regprocedure(req.signature), 'EXECUTE'), false))
                AND NOT EXISTS (
                    SELECT 1 FROM unnest(ARRAY[
                        'andril_identity.admin_permission_grants',
                        'andril_identity.admin_permission_grant_audit'
                    ]) AS tbl(name)
                    WHERE EXISTS (
                        SELECT 1 FROM pg_catalog.pg_class c
                        WHERE c.oid = to_regclass(tbl.name)
                          AND (pg_has_role(current_user, c.relowner, 'MEMBER')
                               OR has_any_column_privilege(c.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
                               OR has_table_privilege(c.oid, 'DELETE,TRUNCATE'))))
                """, conn, tx);

            var ok = await check.ExecuteScalarAsync(cancellationToken) is true;
            await tx.RollbackAsync(cancellationToken);
            if (!ok)
                throw new InvalidOperationException("Admin runtime database role privileges violate least-privilege policy.");
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
