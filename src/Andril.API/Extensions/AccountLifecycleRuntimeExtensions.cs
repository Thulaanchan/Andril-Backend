using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.Accounts;
using Andril.Shared.Authentication;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

public static class AccountLifecycleRuntimeExtensions
{
    private sealed record OwnerLifecycleRuntimeEnabled;
    private sealed record ModuleLifecycleRuntimeEnabled;

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ModuleTransitionPayload(
        bool SocialOptIn = false,
        long? ExpectedRevision = null);

    public static IServiceCollection AddVerifiedAccountLifecycle(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var ownerEnabled = configuration.GetValue<bool>("AccountLifecycle:Owner:Enabled");
        var modulesEnabled = configuration.GetValue<bool>("AccountLifecycle:Modules:Enabled");
        if (!ownerEnabled && !modulesEnabled)
        {
            return services;
        }

        services.AddHttpContextAccessor();
        services.TryAddScoped<LiveAccountOwnerLifecycleAuthority>();
        services.TryAddScoped<IAccountOwnerLifecycleAuthority>(sp => sp.GetRequiredService<LiveAccountOwnerLifecycleAuthority>());

        if (ownerEnabled)
        {
            services.AddSingleton(new OwnerLifecycleRuntimeEnabled());
            services.AddAccountOwnerLifecycle(sp => sp.GetRequiredService<IAccountOwnerLifecycleAuthority>());
        }

        if (modulesEnabled)
        {
            services.AddSingleton(new ModuleLifecycleRuntimeEnabled());
            services.AddScoped<PostgresModuleLifecycleRuntimeStore>();
            services.AddScoped<IModuleLifecycleStore>(sp => sp.GetRequiredService<PostgresModuleLifecycleRuntimeStore>());
            services.AddScoped<IModuleNavigationReader>(sp => sp.GetRequiredService<PostgresModuleLifecycleRuntimeStore>());
            services.AddScoped<OfflineModuleLifecycleService>();
            services.AddScoped<ModuleNavigationService>();
        }

        return services;
    }

    public static WebApplication MapVerifiedAccountLifecycle(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        if (app.Services.GetService<OwnerLifecycleRuntimeEnabled>() is not null)
        {
            app.MapAccountOwnerLifecycle();
        }

        if (app.Services.GetService<ModuleLifecycleRuntimeEnabled>() is not null)
        {
            var group = app.MapGroup("/api/v1/account/modules")
                .RequireAuthorization()
                .AddEndpointFilter<ActiveAccountOwnerFilter>()
                .WithTags("Account Module Lifecycle");

            group.MapGet("/status", async (
                HttpContext context,
                ICurrentUser currentUser,
                IOnboardingIdentity identity,
                ModuleNavigationService navigation) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.Pragma = "no-cache";
                var ct = context.RequestAborted;
                ct.ThrowIfCancellationRequested();

                if (!currentUser.IsAuthenticated || currentUser.UserId is not Guid subject || subject == Guid.Empty)
                    return Results.Problem(statusCode: StatusCodes.Status401Unauthorized);
                if (!identity.IsConfirmedFor(subject))
                    return Results.Problem(statusCode: StatusCodes.Status403Forbidden);

                var learning = await navigation.ReadOwnStatusAsync("learning", ct);
                var hobbies = await navigation.ReadOwnStatusAsync("hobbies", ct);
                var social = await navigation.ReadOwnStatusAsync("social", ct);
                var all = new[] { learning, hobbies, social };
                if (all.Any(x => x.State == ModuleNavigationState.Unavailable))
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable);
                if (all.Any(x => x.State == ModuleNavigationState.Denied))
                    return Results.Problem(statusCode: StatusCodes.Status403Forbidden);

                static LifecycleModuleStatus Project(ModuleNavigationStatus item) => item.State switch
                {
                    ModuleNavigationState.Active => new("active", item.Revision),
                    ModuleNavigationState.Inactive => new("inactive", item.Revision),
                    _ => new("neverActivated")
                };

                return Results.Ok(new LifecycleModuleStatuses(Project(learning), Project(hobbies), Project(social)));
            })
                .WithName("AccountModuleStatusesV1")
                .Produces<LifecycleModuleStatuses>()
                .ProducesProblem(401)
                .ProducesProblem(403)
                .ProducesProblem(503);

            foreach (var operation in new[]
            {
                ModuleLifecycleOperation.Activate,
                ModuleLifecycleOperation.Reactivate,
                ModuleLifecycleOperation.Deactivate
            })
            {
                var routeOp = operation.ToString().ToLowerInvariant();
                group.MapPost("/{module}/" + routeOp, async (
                    string module,
                    HttpContext context,
                    ICurrentUser currentUser,
                    IOnboardingIdentity identity,
                    IAccountRepository accounts,
                    OfflineModuleLifecycleService service) =>
                {
                    context.Response.Headers.CacheControl = "no-store";
                    context.Response.Headers.Pragma = "no-cache";
                    var ct = context.RequestAborted;
                    ct.ThrowIfCancellationRequested();

                    if (!currentUser.IsAuthenticated || currentUser.UserId is not Guid subject || subject == Guid.Empty)
                        return Results.Problem(statusCode: StatusCodes.Status401Unauthorized);
                    if (!identity.IsConfirmedFor(subject))
                        return Results.Problem(statusCode: StatusCodes.Status403Forbidden);

                    if (!context.Request.Headers.TryGetValue("Idempotency-Key", out var keys) || keys.Count != 1
                        || !Guid.TryParseExact(keys[0], "D", out var requestKey) || requestKey == Guid.Empty)
                    {
                        return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Valid Idempotency-Key required.");
                    }

                    ModuleTransitionPayload? body;
                    try
                    {
                        body = await context.Request.ReadFromJsonAsync<ModuleTransitionPayload>(ct);
                    }
                    catch (JsonException)
                    {
                        return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid module lifecycle payload.");
                    }

                    if (body is null)
                        return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Request payload required.");

                    try
                    {
                        var normModule = module.Trim().ToLowerInvariant();
                        var account = await accounts.FindBySubjectAsync(subject, ct);
                        if (account is null || account.Id == Guid.Empty || account.SupabaseUserId != subject)
                            return Results.Problem(statusCode: StatusCodes.Status403Forbidden);

                        var command = new ModuleLifecycleCommand(
                            normModule,
                            requestKey,
                            body.SocialOptIn,
                            body.ExpectedRevision,
                            operation,
                            new(account.Id, normModule));
                        var result = await service.ExecuteAsync(subject, command, Guid.NewGuid(), ct);

                        return Results.Ok(new LifecycleDeactivationResponse(
                            result.Module,
                            result.State,
                            result.Revision > 0 ? result.Revision : null,
                            result.Revision > 0 ? result.StateChangedAtUtc : null,
                            result.NoTransitionOutcome ?? routeOp));
                    }
                    catch (ModuleLifecycleException error)
                    {
                        var status = error.Denial switch
                        {
                            ModuleLifecycleDenial.ConflictingTransition or ModuleLifecycleDenial.AlreadyInactive => StatusCodes.Status409Conflict,
                            ModuleLifecycleDenial.MembershipMissing => StatusCodes.Status404NotFound,
                            ModuleLifecycleDenial.StaleEvidence or ModuleLifecycleDenial.EvidenceUnavailable => StatusCodes.Status503ServiceUnavailable,
                            _ => StatusCodes.Status403Forbidden
                        };
                        return Results.Problem(statusCode: status, title: "Module lifecycle transition denied.");
                    }
                    catch (Exception ex) when (ex is AccountStoreUnavailableException or ModuleLifecycleCommitUnknownException or DbException or TimeoutException)
                    {
                        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Module lifecycle unavailable.");
                    }
                })
                    .WithName("AccountModule" + operation + "V1")
                    .Produces<LifecycleDeactivationResponse>()
                    .ProducesProblem(400)
                    .ProducesProblem(401)
                    .ProducesProblem(403)
                    .ProducesProblem(404)
                    .ProducesProblem(409)
                    .ProducesProblem(503);
            }
        }

        return app;
    }
}
