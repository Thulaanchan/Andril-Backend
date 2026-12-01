using System.Text.Json;
using System.Text.Json.Serialization;
using Andril.API.Authorization.Hobbies;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Hobbies.Map.LocationValidation;
using Andril.Hobbies.Map.Places;
using Andril.Persistence.Configurations;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Hobbies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

public static class HobbiesMapRuntimeExtensions
{
    private sealed record MapRuntimeOptions(string RuntimeRole);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record StartCaptureSessionPayload(Guid AttractionId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record CompleteCaptureSessionPayload(Guid AttractionId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record SubmitContributionPayload(
        Guid AttractionId,
        Guid CaptureSessionId,
        double Latitude,
        double Longitude,
        double AccuracyMeters,
        DateTimeOffset CapturedAtUtc,
        string? PrivatePhotoStorageObjectKey,
        string? Description);

    public static IServiceCollection AddVerifiedHobbiesMap(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Hobbies:Map:Enabled"))
        {
            return services;
        }

        var role = HobbiesRuntimeSqlSessionHelper.ValidateRuntimeRole(
            configuration["Hobbies:Map:RuntimeRole"], "Hobbies Map");
        var connectionString = HobbiesRuntimeSqlSessionHelper.ResolveConnectionString(
            configuration, "Hobbies:Map", "HobbiesMap");

        services.AddHttpContextAccessor();
        services.AddSingleton(new MapRuntimeOptions(role));
        services.AddSingleton(sp =>
            new HobbiesRlsTransactionInterceptor<HobbiesMapDbContext>(sp.GetRequiredService<IHttpContextAccessor>(), role));

        services.AddDbContext<HobbiesMapDbContext>((sp, options) =>
        {
            options.UseNpgsql(connectionString, HobbiesDatabaseOptions.ConfigureMapHistory);
            options.AddInterceptors(sp.GetRequiredService<HobbiesRlsTransactionInterceptor<HobbiesMapDbContext>>());
        });

        services.TryAddScoped<IHobbiesGalleryProfileAccessReader, AccountBackedHobbiesProfileAccessReader>();
        services.TryAddScoped<AccountBackedGalleryActorResolver>();
        services.TryAddScoped<IGalleryActorContext, HobbiesRequestActorState>();
        services.TryAddScoped<IMapCaptureSessionAccessReader, AccountBackedMapCaptureSessionAccessReader>();

        services.AddScoped<IMapAttractionRepository>(sp =>
            new MapAttractionRepository<HobbiesMapDbContext>(sp.GetRequiredService<HobbiesMapDbContext>()));
        services.AddScoped<IMapContributionCaptureSessionRepository>(sp =>
            new MapContributionCaptureSessionRepository<HobbiesMapDbContext>(sp.GetRequiredService<HobbiesMapDbContext>()));
        services.AddScoped<IMapContributionRepository>(sp =>
            new MapContributionRepository<HobbiesMapDbContext>(sp.GetRequiredService<HobbiesMapDbContext>()));
        services.TryAddScoped<IMapContributionAttractionAccessReader, PostgresMapAttractionAccessReader>();
        services.TryAddScoped<IMapContributionPhotoEvidenceReader, DenyAllMapContributionPhotoEvidenceReader>();
        services.TryAddScoped<IMapAttractionDiscoveryVisibilityReader, DenyAllMapAttractionDiscoveryVisibilityReader>();

        services.AddScoped<MapContributionCaptureSessionService>(sp =>
            new MapContributionCaptureSessionService(
                sp.GetRequiredService<IMapContributionCaptureSessionRepository>(),
                sp.GetRequiredService<IMapCaptureSessionAccessReader>(),
                sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<MapAttractionDiscoveryService>(sp =>
            new MapAttractionDiscoveryService(
                sp.GetRequiredService<IMapAttractionRepository>(),
                sp.GetRequiredService<IMapAttractionDiscoveryVisibilityReader>(),
                sp.GetRequiredService<IGalleryActorContext>()));
        services.AddScoped<MapContributionOwnerStatusService>(sp =>
            new MapContributionOwnerStatusService(
                sp.GetRequiredService<IMapContributionRepository>(),
                sp.GetRequiredService<IGalleryActorContext>()));

        return services;
    }

    public static WebApplication MapVerifiedHobbiesMap(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<MapRuntimeOptions>() is null)
        {
            return app;
        }

        var group = app.MapGroup("/api/v1/hobbies/map")
            .RequireAuthorization()
            .WithTags("Hobbies Map");

        group.MapPost("/capture-sessions", async (
            HttpContext context,
            HobbiesMapDbContext db,
            IGalleryActorContext actors,
            IMapContributionAttractionAccessReader attractionAccess,
            MapContributionCaptureSessionService sessions) =>
        {
            StartCaptureSessionPayload? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<StartCaptureSessionPayload>(context.RequestAborted);
            }
            catch (JsonException)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            if (body is null || body.AttractionId == Guid.Empty)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            return await HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: true,
                async (ownerProfileId, ct) =>
                {
                    if (!await attractionAccess.IsEligibleForContributionAsync(body.AttractionId, ownerProfileId, ct))
                    {
                        return Results.Forbid();
                    }

                    var session = await sessions.StartAsync(body.AttractionId, ct);
                    return session is null
                        ? Results.Forbid()
                        : Results.Ok(new
                        {
                            sessionId = session.SessionId,
                            attractionId = session.AttractionId,
                            startedAtUtc = session.StartedAtUtc,
                            completedAtUtc = session.CompletedAtUtc
                        });
                });
        })
            .WithName("HobbiesMapStartCaptureSessionV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapPost("/capture-sessions/{sessionId:guid}/complete", async (
            Guid sessionId,
            HttpContext context,
            HobbiesMapDbContext db,
            IGalleryActorContext actors,
            MapContributionCaptureSessionService sessions) =>
        {
            CompleteCaptureSessionPayload? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<CompleteCaptureSessionPayload>(context.RequestAborted);
            }
            catch (JsonException)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            if (sessionId == Guid.Empty || body is null || body.AttractionId == Guid.Empty)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            return await HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: true,
                async (_, ct) => await sessions.CompleteAsync(sessionId, body.AttractionId, ct)
                    ? Results.NoContent()
                    : Results.Forbid());
        })
            .WithName("HobbiesMapCompleteCaptureSessionV1")
            .Produces(204)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapGet("/attractions", (
            int? offset,
            int? limit,
            HttpContext context,
            HobbiesMapDbContext db,
            IGalleryActorContext actors,
            MapAttractionDiscoveryService discovery) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: false,
                async (_, ct) =>
                {
                    var query = new MapAttractionDiscoveryQuery(offset ?? 0, limit ?? 50);
                    var result = await discovery.DiscoverAsync(query, ct);
                    return result.Outcome switch
                    {
                        MapAttractionDiscoveryOutcome.Success => Results.Ok(result.Items),
                        MapAttractionDiscoveryOutcome.Denied => Results.Forbid(),
                        _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable)
                    };
                }))
            .WithName("HobbiesMapDiscoverAttractionsV1")
            .Produces(200)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapGet("/contributions/{contributionId:guid}", (
            Guid contributionId,
            HttpContext context,
            HobbiesMapDbContext db,
            IGalleryActorContext actors,
            MapContributionOwnerStatusService statuses) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: false,
                async (_, ct) =>
                {
                    var status = await statuses.GetMineAsync(contributionId, ct);
                    return status is null
                        ? Results.NotFound()
                        : Results.Ok(new
                        {
                            contributionId = status.ContributionId,
                            moderationStatus = status.Status.ToString()
                        });
                }))
            .WithName("HobbiesMapGetContributionStatusV1")
            .Produces(200)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        group.MapPost("/contributions", async (
            HttpContext context,
            HobbiesMapDbContext db,
            IGalleryActorContext actors,
            IMapCaptureSessionAccessReader captureAccess,
            IMapContributionCaptureSessionRepository captureSessions,
            IMapAttractionRepository attractions,
            IMapContributionPhotoEvidenceReader photoEvidence,
            IMapContributionAttractionAccessReader attractionAccess,
            TimeProvider clock) =>
        {
            SubmitContributionPayload? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<SubmitContributionPayload>(context.RequestAborted);
            }
            catch (JsonException)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            if (body is null
                || body.AttractionId == Guid.Empty
                || body.CaptureSessionId == Guid.Empty
                || !double.IsFinite(body.Latitude)
                || !double.IsFinite(body.Longitude)
                || !double.IsFinite(body.AccuracyMeters)
                || body.AccuracyMeters <= 0d)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            return await HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: true,
                async (ownerProfileId, ct) =>
                {
                    if (!await attractionAccess.IsEligibleForContributionAsync(body.AttractionId, ownerProfileId, ct))
                    {
                        return Results.Forbid();
                    }

                    var attraction = await attractions.FindByIdAsync(body.AttractionId, ct);
                    if (attraction is null)
                    {
                        return Results.Forbid();
                    }

                    var locationEvidence = new MapContributionLocationEvidence(
                        body.Latitude,
                        body.Longitude,
                        attraction.Latitude,
                        attraction.Longitude,
                        body.AccuracyMeters,
                        body.CapturedAtUtc,
                        body.CapturedAtUtc);
                    var preflight = new MapContributionSubmissionPreflight(
                        captureAccess, captureSessions, attractions, photoEvidence, clock);
                    var prepared = await preflight.PrepareAsync(
                        body.AttractionId,
                        body.CaptureSessionId,
                        locationEvidence,
                        body.PrivatePhotoStorageObjectKey,
                        body.Description,
                        ct);
                    if (prepared is null)
                    {
                        return Results.Forbid();
                    }

                    var writer = context.RequestServices.GetService<IMapContributionSubmissionWriter>();
                    if (writer is null)
                    {
                        return Results.Problem(
                            statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "Map submission persistence writer is unavailable without approved transaction authorization.");
                    }

                    var service = new MapContributionSubmissionService(preflight, writer);
                    var result = await service.SubmitAsync(
                        body.AttractionId,
                        body.CaptureSessionId,
                        locationEvidence,
                        body.PrivatePhotoStorageObjectKey,
                        body.Description,
                        ct);

                    return result.Outcome switch
                    {
                        MapSubmissionOutcome.Created or MapSubmissionOutcome.ExistingAuthorized =>
                            Results.Ok(new { outcome = result.Outcome.ToString(), contributionId = result.ContributionId }),
                        MapSubmissionOutcome.Denied => Results.Forbid(),
                        _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable)
                    };
                });
        })
            .WithName("HobbiesMapSubmitContributionV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        return app;
    }
}
