using System.Text.Json;
using Andril.API.Authentication;
using Andril.API.Authorization.Hobbies;
using Andril.Hobbies.Connections;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Preferences;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Hobbies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

internal sealed record HobbiesCommunityRuntimeOptions(string RuntimeRole);

/// <summary>
/// Opt-in HTTP and PostgreSQL runtime composition for Hobbies Preferences and People Discovery/Connections.
/// Enforces active C04 Hobbies actor identity and strictly excludes Event routes or capabilities.
/// </summary>
public static class HobbiesCommunityRuntimeExtensions
{
    public static IServiceCollection AddVerifiedHobbiesCommunity(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Hobbies:Community:Enabled"))
        {
            return services;
        }

        if (configuration.GetValue<bool>("Hobbies:Events:Enabled")
            || configuration.GetValue<bool>("Hobbies:Community:EnableEvents"))
        {
            throw new InvalidOperationException("Hobbies Community excludes Event capabilities.");
        }

        var role = HobbiesRuntimeSqlSessionHelper.ValidateRuntimeRole(
            configuration["Hobbies:Community:RuntimeRole"], "Hobbies Community");
        var connectionString = HobbiesRuntimeSqlSessionHelper.ResolveConnectionString(
            configuration, "Hobbies:Community", "HobbiesCommunity");

        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new HobbiesCommunityRuntimeOptions(role));
        services.AddSingleton(sp =>
            new HobbiesRlsTransactionInterceptor<HobbiesCommunityDbContext>(
                sp.GetRequiredService<IHttpContextAccessor>(), role));

        services.AddDbContextFactory<HobbiesCommunityDbContext>((sp, options) =>
        {
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_HobbiesCommunity", "andril_hobbies"));
            options.AddInterceptors(sp.GetRequiredService<HobbiesRlsTransactionInterceptor<HobbiesCommunityDbContext>>());
        }, ServiceLifetime.Scoped);

        services.TryAddScoped<IHobbiesGalleryProfileAccessReader, AccountBackedHobbiesProfileAccessReader>();
        services.TryAddScoped<AccountBackedGalleryActorResolver>();
        services.TryAddScoped<IGalleryActorContext, HobbiesRequestActorState>();
        services.AddScoped<HobbiesCommunityRepository>(sp =>
            new HobbiesCommunityRepository(
                sp.GetRequiredService<IDbContextFactory<HobbiesCommunityDbContext>>(),
                sp.GetRequiredService<IGalleryActorContext>(),
                sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<IHobbiesPreferencesRepository>(sp =>
            sp.GetRequiredService<HobbiesCommunityRepository>());
        services.AddScoped<IHobbiesDiscoveryAndConnectionRepository>(sp =>
            sp.GetRequiredService<HobbiesCommunityRepository>());

        return services;
    }

    public static WebApplication MapVerifiedHobbiesCommunity(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<HobbiesCommunityRuntimeOptions>() is null)
        {
            return app;
        }

        var group = app.MapGroup("/api/v1/hobbies")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired())
            .WithTags("Hobbies Community");

        group.MapGet("/preferences", (
            HttpContext context,
            IGalleryActorContext actors,
            IHobbiesPreferencesRepository repository) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors, async (_, ct) => MapResult(await repository.ReadAsync(ct))))
            .WithName("HobbiesReadPreferencesV1")
            .Produces(200)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapPut("/preferences", async (
            HttpContext context,
            IGalleryActorContext actors,
            IHobbiesPreferencesRepository repository) =>
        {
            UpdateHobbiesPreferencesPayload? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<UpdateHobbiesPreferencesPayload>(context.RequestAborted);
            }
            catch (JsonException)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            if (body?.Interests is null)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            return await HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors, async (_, ct) =>
                    MapResult(await repository.UpsertAsync(
                        body.Interests,
                        body.ActivityStyle,
                        body.IsDiscoverableForConnections,
                        body.ExpectedRevision,
                        ct)));
        })
            .WithName("HobbiesUpsertPreferencesV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(409)
            .ProducesProblem(503);

        group.MapGet("/people", (
            string? q,
            int? limit,
            HttpContext context,
            IGalleryActorContext actors,
            IHobbiesDiscoveryAndConnectionRepository repository) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors, async (_, ct) =>
                {
                    var result = await repository.DiscoverPeopleAsync(q, limit ?? 25, ct);
                    return result.Outcome switch
                    {
                        HobbiesCommunityOutcome.Available => Results.Ok(new { people = result.People }),
                        HobbiesCommunityOutcome.Invalid => Results.BadRequest(),
                        HobbiesCommunityOutcome.Denied => Results.Forbid(),
                        _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable)
                    };
                }))
            .WithName("HobbiesDiscoverPeopleV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapGet("/connections", (
            HttpContext context,
            IGalleryActorContext actors,
            IHobbiesDiscoveryAndConnectionRepository repository) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors, async (_, ct) => MapConnectionResult(await repository.ListAsync(ct))))
            .WithName("HobbiesListConnectionsV1")
            .Produces(200)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapPost("/connections", async (
            HttpContext context,
            IGalleryActorContext actors,
            IHobbiesDiscoveryAndConnectionRepository repository) =>
        {
            RequestHobbiesConnectionPayload? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<RequestHobbiesConnectionPayload>(context.RequestAborted);
            }
            catch (JsonException)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            if (body is null || body.TargetProfileId == Guid.Empty)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            return await HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors, async (_, ct) =>
                    MapConnectionResult(await repository.RequestAsync(body.TargetProfileId, ct)));
        })
            .WithName("HobbiesRequestConnectionV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(409)
            .ProducesProblem(503);

        group.MapPost("/connections/{connectionId:guid}/action", async (
            Guid connectionId,
            HttpContext context,
            IGalleryActorContext actors,
            IHobbiesDiscoveryAndConnectionRepository repository) =>
        {
            TransitionHobbiesConnectionPayload? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<TransitionHobbiesConnectionPayload>(context.RequestAborted);
            }
            catch (JsonException)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            if (connectionId == Guid.Empty || body is null || !Enum.IsDefined(body.Action) || body.ExpectedRevision < 1)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            return await HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors, async (_, ct) =>
                    MapConnectionResult(await repository.TransitionAsync(
                        connectionId, body.Action, body.ExpectedRevision, ct)));
        })
            .WithName("HobbiesTransitionConnectionV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(409)
            .ProducesProblem(503);

        return app;
    }

    private static IResult MapResult(HobbiesPreferencesResult result) =>
        result.Outcome switch
        {
            HobbiesCommunityOutcome.Available or HobbiesCommunityOutcome.Saved => Results.Ok(result.Preferences),
            HobbiesCommunityOutcome.Invalid => Results.BadRequest(),
            HobbiesCommunityOutcome.Denied => Results.Forbid(),
            HobbiesCommunityOutcome.Conflict => Results.Conflict(),
            _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable)
        };

    private static IResult MapConnectionResult(HobbiesConnectionResult result) =>
        result.Outcome switch
        {
            HobbiesCommunityOutcome.Available when result.Connections is not null =>
                Results.Ok(new { connections = result.Connections }),
            HobbiesCommunityOutcome.Saved when result.Connection is not null =>
                Results.Ok(result.Connection),
            HobbiesCommunityOutcome.Invalid => Results.BadRequest(),
            HobbiesCommunityOutcome.Denied => Results.Forbid(),
            HobbiesCommunityOutcome.NotFound => Results.NotFound(),
            HobbiesCommunityOutcome.Conflict => Results.Conflict(),
            _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable)
        };

    private sealed record UpdateHobbiesPreferencesPayload(
        IReadOnlyList<string>? Interests,
        string? ActivityStyle,
        bool IsDiscoverableForConnections,
        long? ExpectedRevision);

    private sealed record RequestHobbiesConnectionPayload(Guid TargetProfileId);

    private sealed record TransitionHobbiesConnectionPayload(HobbiesConnectionAction Action, long ExpectedRevision);
}
