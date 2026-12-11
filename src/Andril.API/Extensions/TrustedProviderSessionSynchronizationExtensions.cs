using Andril.API.Authentication;
using Andril.Common.Accounts;
using Andril.Persistence.Repositories.Economy;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;

namespace Andril.API.Extensions;

// M2-approved explicit ingress. Opt-in via AccountSessions:TrustedRegistration:Enabled (fail-closed startup validation).
// This is an explicit session-establishment command, never a GET/read side effect.
internal static class TrustedProviderSessionSynchronizationExtensions
{
    private sealed record RegistrationEnabled;

    internal static IServiceCollection AddTrustedProviderSessionSynchronization(this IServiceCollection services,
        IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("AccountSessions:TrustedRegistration:Enabled")) return services;
        if (!configuration.GetValue<bool>("AccountSessions:Enabled"))
            throw new InvalidOperationException("Canonical owned-session runtime is required.");
        var reader = configuration.GetConnectionString("FinancialSessionRevisionReader");
        var writer = configuration.GetConnectionString("FinancialSessionAuthorityWriter");
        if (string.IsNullOrWhiteSpace(reader) || string.IsNullOrWhiteSpace(writer))
            throw new InvalidOperationException("Separate approved reader/writer bindings are required.");
        services.AddSingleton<ITrustedProviderSessionStore>(new PostgresTrustedProviderSessionStore(reader, writer));
        services.AddScoped<ITrustedProviderSessionSource, VerifiedAuthenticationSessionSource>();
        services.AddScoped<TrustedProviderSessionSynchronizer>();
        services.AddSingleton(new RegistrationEnabled());
        return services;
    }

    internal static WebApplication MapTrustedProviderSessionSynchronization(this WebApplication app)
    {
        if (app.Services.GetService<RegistrationEnabled>() is null) return app;
        app.MapPost("/api/v1/account/sessions/synchronize", async (HttpContext context,
            TrustedProviderSessionSynchronizer synchronizer) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";
            if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true
                || context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding")
                || context.Request.Query.Count > 0) return Results.BadRequest();
            try
            {
                var result = await synchronizer.SynchronizeAsync(context.RequestAborted);
                return result.Status switch
                {
                    ProviderSessionSyncStatus.Synchronized => Results.Ok(new { revision = result.Revision }),
                    ProviderSessionSyncStatus.Denied => Results.Problem(statusCode: 403, title: "Session establishment denied"),
                    _ => Results.StatusCode(503)
                };
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.SerializationFailure)
            { return Results.Conflict(); }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            { return Results.Problem(statusCode: 403, title: "Session authority write denied"); }
            catch (AccountAuthenticationRequiredException) { return Results.Unauthorized(); }
            catch (Exception error) when (error is AccountStoreUnavailableException or FinancialContractException)
            { return Results.StatusCode(503); }
            catch (Exception error) when (error is NpgsqlException or InvalidOperationException or TimeoutException)
            { return Results.StatusCode(503); }
        }).RequireAuthorization().WithMetadata(new ConfirmedIdentityRequired())
          .WithName("AccountSessionSynchronizeV1");
        return app;
    }
}
