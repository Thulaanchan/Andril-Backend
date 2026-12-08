using System.Globalization;
using System.Net.Http.Headers;
using Andril.API.Authentication;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Andril.API.Middleware;

public sealed class ConfirmedAccountIdentityMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ISupabaseUserVerifier verifier, IProblemDetailsService problems)
    {
        // Other members' routes retain their existing authorization behavior.
        if (!IdentityProtectedRoutes.Contains(context)
            || VerifiedUserSubject.GetId(context.User) is not Guid subject)
        {
            await next(context);
            return;
        }
        if (!AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization.ToString(), out var header)
            || !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(header.Parameter))
        {
            WriteUnauthorized(context);
            return;
        }

        var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        if (!HasValidJwtExpiry(context, clock.GetUtcNow()))
        {
            WriteUnauthorized(context);
            return;
        }

        var result = await verifier.VerifyAsync(subject, header.Parameter, context.RequestAborted);
        if (result == SupabaseUserVerification.Confirmed)
        {
            // Re-check token expiry after upstream verification completes.
            if (!HasValidJwtExpiry(context, clock.GetUtcNow()))
            {
                WriteUnauthorized(context);
                return;
            }

            var sessionStatus = await VerifyCurrentProviderSessionAsync(context, subject, clock);
            if (sessionStatus == 401)
            {
                WriteUnauthorized(context);
                return;
            }

            if (sessionStatus == 503)
            {
                await WriteUnavailableAsync(context, problems);
                return;
            }

            context.Features.Set(new ConfirmedIdentityFeature(subject));
            await next(context);
            return;
        }
        var status = result == SupabaseUserVerification.Unconfirmed ? 403 : result == SupabaseUserVerification.Unauthorized ? 401 : 503;
        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        if (status == 401)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return;
        }
        var problem = new ProblemDetails { Status = status,
            Title = status == 403 ? "Email confirmation required" : "Identity verification unavailable" };
        if (status == 403 && IdentityProtectedRoutes.IsOnboarding(context.Request.Path))
            problem.Extensions["nextStep"] = "verify_identity";
        await problems.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = problem
        });
    }

    private static bool HasValidJwtExpiry(HttpContext context, DateTimeOffset now)
    {
        var expirations = context.User.FindAll("exp").ToArray();
        if (expirations.Length == 0)
            return true;

        if (expirations.Length != 1
            || !long.TryParse(expirations[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return false;

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds) > now;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static async Task<int> VerifyCurrentProviderSessionAsync(
        HttpContext context,
        Guid subject,
        TimeProvider clock)
    {
        var sessionReader = context.RequestServices.GetService<IProviderCurrentSessionReader>();
        if (sessionReader is null)
        {
            // A configured Accounts grant issuer can mint database authority only
            // after current provider-session authority is available to this host.
            var configuration = context.RequestServices.GetService<IConfiguration>();
            return string.IsNullOrWhiteSpace(configuration?.GetConnectionString("AndrilAccountsGrantIssuer"))
                ? 200 : 503;
        }

        // LiveWalletReadAuthority enforces account existence before provider-session lookup on GET /api/v1/economy/wallet.
        if (HttpMethods.IsGet(context.Request.Method)
            && context.Request.Path.Equals(new PathString("/api/v1/economy/wallet"), StringComparison.OrdinalIgnoreCase)
            && context.RequestServices.GetService<IPhase04FinancialAuthority>() is not null)
        {
            return 200;
        }

        var sessions = context.User.FindAll("session_id").ToArray();
        if (sessions.Length != 1 || !Guid.TryParse(sessions[0].Value, out var sessionId) || sessionId == Guid.Empty)
            return 401;

        ProviderCurrentSession upstream;
        try
        {
            upstream = await sessionReader.ReadAsync(subject, sessionId, context.RequestAborted);
        }
        catch (FinancialContractException)
        {
            return 503;
        }

        var now = clock.GetUtcNow();
        if (!HasValidJwtExpiry(context, now)
            || !upstream.Valid
            || upstream.Subject != subject
            || upstream.Session != sessionId
            || (upstream.ValidUntil is { } until && until <= now))
        {
            return 401;
        }

        if (string.IsNullOrWhiteSpace(upstream.Checkpoint))
        {
            return 503;
        }

        // /api/v1/account/sessions/current owns its revoked-session response (403 Forbidden).
        var isCurrentSessionEndpoint = HttpMethods.IsGet(context.Request.Method)
            && context.Request.Path.Equals(new PathString("/api/v1/account/sessions/current"), StringComparison.OrdinalIgnoreCase);

        var ownedSessionReader = isCurrentSessionEndpoint
            ? null
            : context.RequestServices.GetService<IOwnedSessionStatusReader>();
        if (ownedSessionReader is not null)
        {
            try
            {
                if (await ownedSessionReader.ReadActiveAsync(subject, sessionId, context.RequestAborted) is false)
                {
                    return 401;
                }
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException or ArgumentException or FinancialContractException)
            {
                return 503;
            }
        }

        return 200;
    }

    private static void WriteUnauthorized(HttpContext context)
    {
        context.Response.StatusCode = 401;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.WWWAuthenticate = "Bearer";
    }

    private static ValueTask WriteUnavailableAsync(HttpContext context, IProblemDetailsService problems)
    {
        context.Response.StatusCode = 503;
        context.Response.Headers.CacheControl = "no-store";
        return problems.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new ProblemDetails
            {
                Status = 503,
                Title = "Identity verification unavailable"
            }
        });
    }
}
