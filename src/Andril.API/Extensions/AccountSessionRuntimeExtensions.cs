using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Andril.API.Authentication;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Npgsql;

namespace Andril.API.Extensions;

public static class AccountSessionRuntimeExtensions
{
    private sealed record SessionRuntimeOptions(string? WriterConnectionString);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RevokeSessionPayload(long ExpectedRevision, string? Operation = "revoke");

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
        services.AddSingleton(new SessionRuntimeOptions(string.IsNullOrWhiteSpace(writerConn) ? null : writerConn));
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

                return Results.Ok(new
                {
                    sessionId = current.Session,
                    valid = current.Valid,
                    validUntilUtc = current.ValidUntil,
                    checkpoint = current.Checkpoint
                });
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
            .Produces(200)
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

                return Results.Ok(new
                {
                    sessionId,
                    operation = op,
                    revision
                });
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
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(409)
            .ProducesProblem(503);

        return app;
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
