using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Andril.API.Authentication;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.OpenApi;
using Npgsql;

namespace Andril.API.Extensions;

public static class AccountSessionRuntimeExtensions
{
    private sealed record SessionRuntimeOptions(string? WriterConnectionString, string? RevisionReaderConnectionString);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RevokeSessionPayload([property: JsonRequired] long ExpectedRevision, string? Operation = "revoke");
    private sealed record CurrentSessionResponse(Guid SessionId, bool Valid, DateTimeOffset? ValidUntilUtc,
        string Checkpoint, long Revision);
    private sealed record RevokeSessionResponse(Guid SessionId, string Operation, long Revision);

    public static IServiceCollection AddVerifiedAccountSessions(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("AccountSessions:Enabled"))
        {
            return services;
        }

        var writerConn = configuration["AccountSessions:WriterConnectionString"]
            ?? configuration.GetConnectionString("FinancialSessionAuthorityWriter");
        var revisionReaderConn = configuration["AccountSessions:RevisionReaderConnectionString"]
            ?? configuration.GetConnectionString("FinancialSessionRevisionReader");
        var options = new SessionRuntimeOptions(
            string.IsNullOrWhiteSpace(writerConn) ? null : writerConn,
            string.IsNullOrWhiteSpace(revisionReaderConn) ? null : revisionReaderConn);
        services.AddSingleton(options);
        if (!string.IsNullOrWhiteSpace(options.RevisionReaderConnectionString))
        {
            services.TryAddSingleton<IOwnedSessionStatusReader>(
                _ => new AccountSessionRuntimeStatusReader(options.RevisionReaderConnectionString!));
        }
        services.AddOpenApi(openApi => openApi.AddOperationTransformer((operation, context, _) =>
        {
            if (context.Description.RelativePath == "api/v1/account/sessions/revoke")
            {
                operation.Parameters ??= [];
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "Idempotency-Key",
                    In = ParameterLocation.Header,
                    Required = true,
                    Description = "Nonempty UUID in canonical D format; retry the same operation with the same key.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" }
                });
            }
            return Task.CompletedTask;
        }));
        return services;
    }

    public static WebApplication MapVerifiedAccountSessions(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var options = app.Services.GetService<SessionRuntimeOptions>();
        if (options is null)
        {
            return app;
        }

        var group = app.MapGroup("/api/v1/account/sessions")
            .RequireAuthorization()
            .WithTags("Account Sessions");

        group.MapGet("/current", async (
            HttpContext context,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            TimeProvider clock) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";
            var ct = context.RequestAborted;
            ct.ThrowIfCancellationRequested();

            if (!TryReadSessionClaims(context, currentUser, identity, clock, out var subject, out var sessionId, out var deniedStatus))
            {
                return Results.Problem(statusCode: deniedStatus, title: "Authenticated session verification denied.");
            }

            var reader = context.RequestServices.GetService<IProviderCurrentSessionReader>();
            if (reader is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Session authority unavailable.");
            }

            try
            {
                var current = await reader.ReadAsync(subject, sessionId, ct);
                var now = clock.GetUtcNow();
                if (!current.Valid || current.Subject != subject || current.Session != sessionId
                    || (current.ValidUntil is { } until && until <= now)
                    || string.IsNullOrWhiteSpace(current.Checkpoint))
                {
                    return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Session is no longer valid.");
                }

                if (string.IsNullOrWhiteSpace(options.RevisionReaderConnectionString))
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Session revision reader unavailable.");

                var local = await ReadCurrentRevisionAsync(
                    options.RevisionReaderConnectionString, subject, sessionId, ct);
                if (local is null)
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Session revision unavailable.");
                if (!local.Value.Active)
                    return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Session is no longer valid.");

                var confirmed = await reader.ReadAsync(subject, sessionId, ct);
                if (!confirmed.Valid || confirmed.Subject != subject || confirmed.Session != sessionId
                    || (confirmed.ValidUntil is { } confirmedUntil && confirmedUntil <= clock.GetUtcNow())
                    || string.IsNullOrWhiteSpace(confirmed.Checkpoint))
                    return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Session is no longer valid.");

                return Results.Ok(new CurrentSessionResponse(confirmed.Session, confirmed.Valid,
                    confirmed.ValidUntil, confirmed.Checkpoint, local.Value.Revision));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Session verification unavailable.");
            }
        })
            .WithName("AccountSessionCurrentV1")
            .Produces<CurrentSessionResponse>(200)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapPost("/revoke", async (
            HttpContext context,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            IAccountRepository accounts,
            TimeProvider clock) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";
            var ct = context.RequestAborted;
            ct.ThrowIfCancellationRequested();

            if (!TryReadSessionClaims(context, currentUser, identity, clock, out var subject, out var sessionId, out var deniedStatus))
            {
                return Results.Problem(statusCode: deniedStatus, title: "Authenticated session verification denied.");
            }

            if (!context.Request.Headers.TryGetValue("Idempotency-Key", out var keys) || keys.Count != 1
                || !Guid.TryParseExact(keys[0], "D", out var eventId) || eventId == Guid.Empty)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Valid Idempotency-Key header is required.");
            }

            RevokeSessionPayload? payload;
            try
            {
                payload = await context.Request.ReadFromJsonAsync<RevokeSessionPayload>(ct);
            }
            catch (JsonException)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid session revocation payload.");
            }

            if (payload is null || payload.ExpectedRevision < 0)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid expectedRevision.");
            }

            var op = string.IsNullOrWhiteSpace(payload.Operation) ? "revoke" : payload.Operation.Trim().ToLowerInvariant();
            if (op is not ("revoke" or "invalidate"))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Operation must be revoke or invalidate.");
            }

            if (string.IsNullOrWhiteSpace(options.WriterConnectionString))
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Session writer unavailable.");
            }

            try
            {
                var account = await accounts.FindBySubjectAsync(subject, ct);
                if (account is null || account.Id == Guid.Empty || account.SupabaseUserId != subject)
                {
                    return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Account unavailable for session revocation.");
                }

                await using var conn = new NpgsqlConnection(options.WriterConnectionString);
                await conn.OpenAsync(ct);
                await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                var revision = await PostgresAuthorityRegistry.ApplySessionAsync(
                    conn,
                    tx,
                    eventId,
                    new(subject, account.Id, sessionId),
                    op,
                    payload.ExpectedRevision,
                    expiresAt: null,
                    providerCheckpoint: $"client:{op}:{eventId:D}",
                    actorReference: $"subject:{subject:N}",
                    decisionReference: $"self_service:{op}",
                    ct);
                await tx.CommitAsync(ct);

                return Results.Ok(new RevokeSessionResponse(sessionId, op, revision));
            }
            catch (PostgresException pg) when (pg.SqlState == PostgresErrorCodes.SerializationFailure)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Session revision conflict.");
            }
            catch (PostgresException pg) when (pg.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Session revocation denied.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Session revocation unavailable.");
            }
        })
            .WithName("AccountSessionRevokeV1")
            .Accepts<RevokeSessionPayload>("application/json")
            .Produces<RevokeSessionResponse>(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(409)
            .ProducesProblem(503);

        return app;
    }

    internal static async Task<bool> IsOwnedSessionActiveAsync(
        IServiceProvider services, Guid subject, Guid session, CancellationToken ct)
    {
        var connection = services.GetService<SessionRuntimeOptions>()?.RevisionReaderConnectionString;
        if (string.IsNullOrWhiteSpace(connection))
            return false;

        try
        {
            var current = await ReadCurrentRevisionAsync(connection, subject, session, ct);
            return current is { Active: true };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is NpgsqlException or TimeoutException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private sealed class AccountSessionRuntimeStatusReader(string connectionString) : IOwnedSessionStatusReader
    {
        public async Task<bool?> ReadActiveAsync(Guid subject, Guid session, CancellationToken ct)
        {
            var current = await ReadCurrentRevisionAsync(connectionString, subject, session, ct);
            return current?.Active;
        }
    }

    private static async Task<(long Revision, bool Active)?> ReadCurrentRevisionAsync(
        string connectionString, Guid subject, Guid session, CancellationToken ct)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString)
        {
            IncludeErrorDetail = false,
            PersistSecurityInfo = false
        };
        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.Database)
            || string.IsNullOrWhiteSpace(settings.Username)
            || (settings.Host is not ("localhost" or "127.0.0.1" or "::1") && settings.SslMode != SslMode.VerifyFull))
            throw new InvalidOperationException("A restricted TLS-verified session revision reader is required.");

        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            await readOnly.ExecuteNonQueryAsync(ct);
        await using (var guard = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM pg_roles WHERE rolname IN (current_user,session_user)
                AND (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole))
              OR EXISTS(SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                WHERE ((n.nspname='andril_security_authority' AND c.relname='sessions')
                   OR (n.nspname='andril_identity' AND c.relname='accounts'))
                  AND (pg_has_role(current_user,c.relowner,'MEMBER') OR pg_has_role(session_user,c.relowner,'MEMBER')))
              OR has_table_privilege(current_user,'andril_identity.accounts','INSERT,UPDATE,DELETE,TRUNCATE')
              OR has_table_privilege(current_user,'andril_security_authority.sessions','INSERT,UPDATE,DELETE,TRUNCATE')
              OR has_function_privilege(current_user,
                'andril_security_authority.apply_session_event(uuid,uuid,uuid,uuid,text,bigint,timestamptz,text,text,text)',
                'EXECUTE')
            """, connection, transaction))
        {
            if (await guard.ExecuteScalarAsync(ct) is not false)
                throw new InvalidOperationException("Session revision reader role is not restricted.");
        }
        await using (var scope = new NpgsqlCommand("""
            SELECT set_config('andril.subject',@subject,true),set_config('andril.authority_read','session',true)
            """, connection, transaction))
        {
            scope.Parameters.AddWithValue("subject", subject.ToString());
            await scope.ExecuteNonQueryAsync(ct);
        }
        Guid account;
        await using (var lookup = new NpgsqlCommand("""
            SELECT id FROM andril_identity.accounts WHERE supabase_user_id=@subject
            """, connection, transaction))
        {
            lookup.Parameters.AddWithValue("subject", subject);
            var id = await lookup.ExecuteScalarAsync(ct);
            if (id is not Guid resolved || resolved == Guid.Empty) return null;
            account = resolved;
        }
        await using (var accountScope = new NpgsqlCommand("""
            SELECT set_config('andril.account',@account,true)
            """, connection, transaction))
        {
            accountScope.Parameters.AddWithValue("account", account.ToString());
            await accountScope.ExecuteNonQueryAsync(ct);
        }
        await using var command = new NpgsqlCommand("""
            SELECT revision,
              revoked_at IS NULL AND invalidated_at IS NULL
              AND (expires_at IS NULL OR expires_at > clock_timestamp()) AS active
            FROM andril_security_authority.sessions
            WHERE account_id=@account AND session_id=@session
            """, connection, transaction);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("session", session);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var revision = reader.GetInt64(0);
        var active = reader.GetBoolean(1);
        if (revision <= 0 || await reader.ReadAsync(ct))
            throw new InvalidOperationException("Session revision evidence is invalid.");
        await reader.CloseAsync();
        await transaction.CommitAsync(ct);
        return (revision, active);
    }

    internal static bool TryReadSessionClaims(
        HttpContext context,
        ICurrentUser currentUser,
        IOnboardingIdentity identity,
        TimeProvider clock,
        out Guid subject,
        out Guid sessionId,
        out int deniedStatusCode)
    {
        subject = Guid.Empty;
        sessionId = Guid.Empty;

        if (!currentUser.IsAuthenticated || currentUser.UserId is not Guid caller || caller == Guid.Empty)
        {
            deniedStatusCode = StatusCodes.Status401Unauthorized;
            return false;
        }

        subject = caller;
        if (!identity.IsConfirmedFor(subject))
        {
            deniedStatusCode = StatusCodes.Status403Forbidden;
            return false;
        }

        var sessionClaims = context.User.FindAll("session_id").ToArray();
        if (sessionClaims.Length != 1 || !Guid.TryParse(sessionClaims[0].Value, out var parsedSession) || parsedSession == Guid.Empty)
        {
            deniedStatusCode = StatusCodes.Status401Unauthorized;
            return false;
        }

        var now = clock.GetUtcNow();
        var expirations = context.User.FindAll("exp").ToArray();
        if (expirations.Length > 1)
        {
            deniedStatusCode = StatusCodes.Status401Unauthorized;
            return false;
        }

        if (expirations.Length == 1)
        {
            if (!long.TryParse(expirations[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            {
                deniedStatusCode = StatusCodes.Status401Unauthorized;
                return false;
            }

            DateTimeOffset tokenExpiry;
            try { tokenExpiry = DateTimeOffset.FromUnixTimeSeconds(seconds); }
            catch (ArgumentOutOfRangeException)
            {
                deniedStatusCode = StatusCodes.Status401Unauthorized;
                return false;
            }

            if (tokenExpiry <= now)
            {
                deniedStatusCode = StatusCodes.Status401Unauthorized;
                return false;
            }
        }

        sessionId = parsedSession;
        deniedStatusCode = StatusCodes.Status200OK;
        return true;
    }
}
