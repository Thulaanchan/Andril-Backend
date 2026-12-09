using System.Text.Json;
using System.Text.Json.Serialization;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.API.Authorization.Hobbies;
using Andril.API.Integrations.Hobbies;
using Andril.API.Integrations.Storage;
using Andril.Common.Accounts.Onboarding;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Hobbies.Map.LocationValidation;
using Andril.Hobbies.Map.Places;
using Andril.Persistence.Configurations;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Hobbies;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

public static class HobbiesMapRuntimeExtensions
{
    private sealed record MapRuntimeOptions(string RuntimeRole, bool EnableModeration, string ModerationPermission);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record StartCaptureSessionPayload(Guid AttractionId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record CompleteCaptureSessionPayload(Guid AttractionId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record DecideMapModerationPayload(Guid DecisionId, MapContributionReviewAction Action, long ExpectedRevision);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ChangeAttractionLifecyclePayload(Guid RequestId, bool IsActive, long ExpectedVersion);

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

        var moderationEnabled = configuration.GetValue<bool>("Hobbies:Map:Moderation:Enabled");
        var moderationPermission = (configuration["Hobbies:Map:Moderation:RequiredPermission"] ?? "hobbies.map.moderation").Trim();
        if (moderationEnabled && string.IsNullOrWhiteSpace(moderationPermission))
        {
            throw new InvalidOperationException("Hobbies Map Moderation requires a non-empty RequiredPermission.");
        }

        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new MapRuntimeOptions(role, moderationEnabled, moderationPermission));
        services.AddSingleton(sp =>
            new HobbiesRlsTransactionInterceptor<HobbiesMapDbContext>(sp.GetRequiredService<IHttpContextAccessor>(), role));

        services.AddDbContextFactory<HobbiesMapDbContext>((sp, options) =>
        {
            options.UseNpgsql(connectionString, HobbiesDatabaseOptions.ConfigureMapHistory);
            options.AddInterceptors(sp.GetRequiredService<HobbiesRlsTransactionInterceptor<HobbiesMapDbContext>>());
        }, ServiceLifetime.Scoped);

        services.TryAddScoped<IHobbiesGalleryProfileAccessReader, AccountBackedHobbiesProfileAccessReader>();
        services.TryAddScoped<AccountBackedGalleryActorResolver>();
        services.TryAddScoped<IGalleryActorContext, HobbiesRequestActorState>();
        services.TryAddScoped<IMapCaptureSessionAccessReader, AccountBackedMapCaptureSessionAccessReader>();
        services.TryAddScoped<IMapSubmissionTransactionAuthorization, AccountBackedMapSubmissionTransactionAuthorization>();
        services.TryAddScoped<IMapContributionSubmissionWriter>(sp =>
            new MapContributionSubmissionWriter(
                sp.GetRequiredService<IDbContextFactory<HobbiesMapDbContext>>(),
                sp.GetRequiredService<IMapSubmissionTransactionAuthorization>(),
                sp.GetRequiredService<TimeProvider>()));

        services.AddScoped<IMapAttractionRepository>(sp =>
            new MapAttractionRepository<HobbiesMapDbContext>(sp.GetRequiredService<HobbiesMapDbContext>()));
        services.AddScoped<IMapContributionCaptureSessionRepository>(sp =>
            new MapContributionCaptureSessionRepository<HobbiesMapDbContext>(sp.GetRequiredService<HobbiesMapDbContext>()));
        services.AddScoped<IMapContributionRepository>(sp =>
            new MapContributionRepository<HobbiesMapDbContext>(sp.GetRequiredService<HobbiesMapDbContext>()));
        services.TryAddScoped<IMapContributionAttractionAccessReader, PostgresMapAttractionAccessReader>();

        var mapStorageOptions = new SupabaseBucketStorageOptions();
        configuration.GetSection("Hobbies:Map:Storage").Bind(mapStorageOptions);
        if (mapStorageOptions.TryResolveTrustedOrigin(SupabaseMapPrivateMediaStorage.Bucket, out var mapOrigin) && mapOrigin is not null)
        {
            var mapSecret = mapStorageOptions.SecretKey!;
            services.AddHttpClient("HobbiesMapPrivateStorage")
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    MaxResponseHeadersLength = 16
                })
                .RedactLoggedHeaders(_ => true)
                .RemoveAllLoggers();
            services.AddSingleton(sp =>
                new SupabaseMapPrivateMediaStorage(
                    mapOrigin,
                    mapSecret,
                    new MapJpegInspector(),
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient("HobbiesMapPrivateStorage")));
            services.AddSingleton<IMapPrivateMediaStorage>(sp =>
                sp.GetRequiredService<SupabaseMapPrivateMediaStorage>());
            services.AddSingleton<IMapPrivateMediaObjectWriter>(sp =>
                sp.GetRequiredService<SupabaseMapPrivateMediaStorage>());
            services.TryAddScoped<IMapOrphanCleanupBatchReconciler>(sp =>
                new PostgresMapOrphanCleanupBatchReconciler(
                    sp.GetRequiredService<IDbContextFactory<HobbiesMapDbContext>>(),
                    sp.GetRequiredService<IMapPrivateMediaObjectWriter>(),
                    sp.GetRequiredService<TimeProvider>()));
            services.TryAddScoped<IMapOwnerMediaManagement>(sp =>
                new PostgresMapOrphanCleanupBatchReconciler(
                    sp.GetRequiredService<IDbContextFactory<HobbiesMapDbContext>>(),
                    sp.GetRequiredService<IMapPrivateMediaObjectWriter>(),
                    sp.GetRequiredService<TimeProvider>()));
            if (configuration.GetValue<bool>("Hobbies:Map:EnableOrphanCleanup"))
            {
                services.AddHostedService<MapOrphanCleanupHostedService>();
            }
            services.AddScoped<IMapPrivateMediaStore>(sp =>
                new MapPrivateMediaStore(
                    sp.GetRequiredService<IDbContextFactory<HobbiesMapDbContext>>(),
                    sp.GetRequiredService<ICurrentUser>(),
                    sp.GetRequiredService<IMapSubmissionTransactionAuthorization>(),
                    sp.GetRequiredService<TimeProvider>()));
            services.AddScoped<MapPrivateMediaService>(sp =>
            {
                var verifier = sp.GetService<IMapCaptureStatementVerifier>();
                var provenance = verifier is null
                    ? (IMapCameraProvenance)new FailClosedMapCameraProvenance()
                    : new VerifiedMapCameraProvenance(verifier);
                return new MapPrivateMediaService(
                    sp.GetRequiredService<ICurrentUser>(),
                    sp.GetRequiredService<IMapCaptureSessionAccessReader>(),
                    sp.GetRequiredService<IMapContributionCaptureSessionRepository>(),
                    sp.GetRequiredService<IMapPrivateMediaStore>(),
                    sp.GetRequiredService<IMapPrivateMediaStorage>(),
                    provenance,
                    sp.GetRequiredService<TimeProvider>());
            });
            services.AddScoped<IMapCameraEvidenceSource>(sp =>
                sp.GetRequiredService<MapPrivateMediaService>());
            services.AddScoped<IMapContributionPhotoEvidenceReader>(sp =>
                sp.GetService<IMapCaptureStatementVerifier>() is null
                    ? new DenyAllMapContributionPhotoEvidenceReader()
                    : new TrustedMapContributionPhotoEvidenceReader(
                        sp.GetRequiredService<ICurrentUser>(),
                        sp.GetRequiredService<IMapCaptureSessionAccessReader>(),
                        sp.GetRequiredService<IMapContributionCaptureSessionRepository>(),
                        sp.GetRequiredService<IMapCameraEvidenceSource>(),
                        sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.TryAddScoped<IMapContributionPhotoEvidenceReader, DenyAllMapContributionPhotoEvidenceReader>();
        }

        if (configuration.GetValue<bool>("Hobbies:Map:EnableDiscoveryVisibility"))
        {
            services.AddScoped<IMapAttractionDiscoveryVisibilityReader>(sp =>
                new PostgresMapAttractionDiscoveryVisibilityReader(
                    sp.GetRequiredService<IDbContextFactory<HobbiesMapDbContext>>()));
        }

        services.TryAddScoped<IMapAttractionDiscoveryVisibilityReader, DenyAllMapAttractionDiscoveryVisibilityReader>();

        if (moderationEnabled)
        {
            services.AddAdminModuleAuthorization();
            services.AddScoped(sp =>
                new AdminPermissionBackedMapModerationAuthorization(
                    sp.GetRequiredService<ICurrentUser>(),
                    sp.GetRequiredService<IOnboardingIdentity>(),
                    sp.GetRequiredService<IAdminPermissionReader>(),
                    moderationPermission));
            services.AddScoped<IMapModerationAuthorization>(sp =>
                sp.GetRequiredService<AdminPermissionBackedMapModerationAuthorization>());
            services.AddScoped<IMapModerationTransactionAuthorization>(sp =>
                sp.GetRequiredService<AdminPermissionBackedMapModerationAuthorization>());
            services.AddScoped<IMapAttractionManagementAuthorization>(sp =>
                sp.GetRequiredService<AdminPermissionBackedMapModerationAuthorization>());
            services.TryAddScoped<IMapModerationEvidenceReader>(sp =>
            {
                var storage = sp.GetService<IMapPrivateMediaStorage>();
                return storage is null
                    ? new DenyAllMapModerationEvidenceReader()
                    : new MapModerationEvidenceReader(
                        sp.GetRequiredService<IDbContextFactory<HobbiesMapDbContext>>(),
                        storage);
            });
            services.AddScoped<IMapModerationRepository>(sp =>
                new MapModerationRepository(
                    sp.GetRequiredService<IDbContextFactory<HobbiesMapDbContext>>(),
                    sp.GetRequiredService<ICurrentUser>(),
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<IMapModerationTransactionAuthorization>()));
            services.AddScoped<MapContributionModerationService>(sp =>
                new MapContributionModerationService(
                    sp.GetRequiredService<ICurrentUser>(),
                    sp.GetRequiredService<IMapModerationAuthorization>(),
                    sp.GetRequiredService<IMapModerationRepository>(),
                    sp.GetRequiredService<IMapModerationEvidenceReader>()));
            services.AddScoped<IMapAttractionLifecycleWriter>(sp =>
                new MapAttractionLifecycleWriter(
                    sp.GetRequiredService<IDbContextFactory<HobbiesMapDbContext>>(),
                    sp.GetRequiredService<IMapAttractionManagementAuthorization>(),
                    sp.GetRequiredService<ICurrentUser>()));
            services.AddScoped<MapAttractionLifecycleService>(sp =>
                new MapAttractionLifecycleService(sp.GetRequiredService<IMapAttractionLifecycleWriter>()));
        }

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

        group.MapPost("/capture-sessions/{sessionId:guid}/photos", async (
            Guid sessionId,
            Guid attractionId,
            HttpContext context,
            HobbiesMapDbContext db,
            IGalleryActorContext actors) =>
        {
            if (sessionId == Guid.Empty || attractionId == Guid.Empty)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            return await HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: false,
                async (_, ct) =>
                {
                    var mediaService = context.RequestServices.GetService<MapPrivateMediaService>();
                    var writer = context.RequestServices.GetService<IMapPrivateMediaObjectWriter>();
                    var verifier = context.RequestServices.GetService<IMapCaptureStatementVerifier>();
                    if (mediaService is null || writer is null || verifier is null)
                    {
                        return Results.Problem(
                            statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "Map private camera capture storage is not configured.");
                    }

                    if (!string.IsNullOrWhiteSpace(context.Request.ContentType)
                        && !context.Request.ContentType.StartsWith("image/jpeg", StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
                    }

                    using var buffer = new MemoryStream();
                    var chunk = new byte[8192];
                    int read;
                    while ((read = await context.Request.Body.ReadAsync(chunk, ct)) > 0)
                    {
                        if (buffer.Length + read > SupabaseMapPrivateMediaStorage.MaximumBytes)
                            return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge);
                        buffer.Write(chunk, 0, read);
                    }
                    if (buffer.Length == 0)
                        return Results.BadRequest();

                    var grant = await mediaService.AuthorizeAsync(attractionId, sessionId, ct);
                    if (grant is null)
                        return Results.Forbid();

                    var uploaded = await mediaService.UploadAsync(
                        attractionId, sessionId, grant.MediaId, grant.Capability, buffer.ToArray(), ct);
                    return !uploaded
                        ? Results.Forbid()
                        : Results.Ok(new
                        {
                            mediaId = grant.MediaId,
                            captureChallenge = grant.CaptureChallenge,
                            uploadExpiresAtUtc = grant.UploadExpiresAt
                        });
                });
        })
            .WithName("HobbiesMapUploadCapturePhotoV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(413)
            .ProducesProblem(503);

        group.MapPost("/capture-sessions/{sessionId:guid}/photos/{mediaId:guid}/complete", (
            Guid sessionId,
            Guid attractionId,
            Guid mediaId,
            HttpContext context,
            HobbiesMapDbContext db,
            IGalleryActorContext actors) =>
        {
            if (sessionId == Guid.Empty || attractionId == Guid.Empty || mediaId == Guid.Empty)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Task.FromResult(Results.BadRequest());
            }

            return HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: false,
                async (_, ct) =>
                {
                    var mediaService = context.RequestServices.GetService<MapPrivateMediaService>();
                    var verifier = context.RequestServices.GetService<IMapCaptureStatementVerifier>();
                    if (mediaService is null || verifier is null)
                    {
                        return Results.Problem(
                            statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "Map private camera capture verification is not configured.");
                    }

                    return await mediaService.CompleteAsync(attractionId, sessionId, mediaId, ct)
                        ? Results.NoContent()
                        : Results.Forbid();
                });
        })
            .WithName("HobbiesMapCompleteCapturePhotoV1")
            .Produces(204)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapGet("/contributions/{contributionId:guid}/photos/{mediaId:guid}", (
            Guid contributionId,
            Guid mediaId,
            HttpContext context,
            HobbiesMapDbContext db,
            IGalleryActorContext actors) =>
        {
            if (contributionId == Guid.Empty || mediaId == Guid.Empty)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Task.FromResult(Results.BadRequest());
            }

            return HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: false,
                async (ownerProfileId, ct) =>
                {
                    var mgmt = context.RequestServices.GetService<IMapOwnerMediaManagement>();
                    if (mgmt is null)
                    {
                        return Results.Problem(
                            statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "Map private media storage is not configured.");
                    }

                    if (Andril.API.Authentication.VerifiedUserSubject.GetId(context.User) is not { } subject)
                        return Results.Unauthorized();

                    var summary = await mgmt.FindOwnedContributionMediaAsync(subject, ownerProfileId, contributionId, mediaId, ct);
                    return summary is null ? Results.NotFound() : Results.Ok(summary);
                });
        })
            .WithName("HobbiesMapGetContributionPhotoMetadataV1")
            .Produces<MapOwnedMediaSummary>(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        group.MapDelete("/capture-sessions/{sessionId:guid}/photos/{mediaId:guid}", (
            Guid sessionId,
            Guid mediaId,
            HttpContext context,
            HobbiesMapDbContext db,
            IGalleryActorContext actors) =>
        {
            if (sessionId == Guid.Empty || mediaId == Guid.Empty)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Task.FromResult(Results.BadRequest());
            }

            return HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: false,
                async (ownerProfileId, ct) =>
                {
                    var mgmt = context.RequestServices.GetService<IMapOwnerMediaManagement>();
                    if (mgmt is null)
                    {
                        return Results.Problem(
                            statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "Map private media storage is not configured.");
                    }

                    if (Andril.API.Authentication.VerifiedUserSubject.GetId(context.User) is not { } subject)
                        return Results.Unauthorized();

                    return await mgmt.DeleteUncommittedMediaAsync(subject, ownerProfileId, sessionId, mediaId, ct)
                        ? Results.NoContent()
                        : Results.Forbid();
                });
        })
            .WithName("HobbiesMapDeleteUncommittedPhotoV1")
            .Produces(204)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        var options = app.Services.GetRequiredService<MapRuntimeOptions>();
        if (options.EnableModeration)
        {
            var moderationPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .AddRequirements(new AdminModulePermissionRequirement(options.ModerationPermission, AdminModuleScope.Hobbies))
                .Build();
            var moderation = app.MapGroup("/api/v1/hobbies/map/moderation")
                .RequireAuthorization(moderationPolicy)
                .WithMetadata(new ConfirmedIdentityRequired())
                .WithTags("Hobbies Map Moderation");

            moderation.MapGet("/attractions/{attractionId:guid}/contributions/{contributionId:guid}/pending", async (
                Guid attractionId,
                Guid contributionId,
                HttpContext context,
                MapContributionModerationService service) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (attractionId == Guid.Empty || contributionId == Guid.Empty)
                    return Results.BadRequest();

                var item = await service.FindPendingAsync(new(attractionId, contributionId), context.RequestAborted);
                return item is null ? Results.NotFound() : Results.Ok(item);
            })
                .WithName("HobbiesMapFindPendingContributionV1")
                .Produces(200)
                .ProducesProblem(400)
                .ProducesProblem(401)
                .ProducesProblem(403)
                .ProducesProblem(404);

            moderation.MapPost("/attractions/{attractionId:guid}/contributions/{contributionId:guid}/decide", async (
                Guid attractionId,
                Guid contributionId,
                HttpContext context,
                MapContributionModerationService service) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                DecideMapModerationPayload? body;
                try
                {
                    body = await context.Request.ReadFromJsonAsync<DecideMapModerationPayload>(context.RequestAborted);
                }
                catch (JsonException)
                {
                    return Results.BadRequest();
                }

                if (attractionId == Guid.Empty || contributionId == Guid.Empty
                    || body is null || body.DecisionId == Guid.Empty || body.ExpectedRevision < 0
                    || !Enum.IsDefined(body.Action))
                {
                    return Results.BadRequest();
                }

                var outcome = await service.DecideAsync(
                    new(attractionId, contributionId), body.DecisionId, body.Action, body.ExpectedRevision,
                    context.RequestAborted);
                return outcome switch
                {
                    MapModerationOutcome.Applied or MapModerationOutcome.Replay =>
                        Results.Ok(new { outcome = outcome.ToString() }),
                    MapModerationOutcome.Denied => Results.Forbid(),
                    MapModerationOutcome.Conflict => Results.Conflict(),
                    MapModerationOutcome.Ineligible => Results.UnprocessableEntity(),
                    _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable)
                };
            })
                .WithName("HobbiesMapDecideContributionV1")
                .Produces(200)
                .ProducesProblem(400)
                .ProducesProblem(401)
                .ProducesProblem(403)
                .ProducesProblem(409)
                .ProducesProblem(422)
                .ProducesProblem(503);

            moderation.MapPost("/attractions/{attractionId:guid}/lifecycle", async (
                Guid attractionId,
                HttpContext context,
                MapAttractionLifecycleService service) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                ChangeAttractionLifecyclePayload? body;
                try
                {
                    body = await context.Request.ReadFromJsonAsync<ChangeAttractionLifecyclePayload>(context.RequestAborted);
                }
                catch (JsonException)
                {
                    return Results.BadRequest();
                }

                if (attractionId == Guid.Empty || body is null || body.RequestId == Guid.Empty || body.ExpectedVersion < 0)
                {
                    return Results.BadRequest();
                }

                var result = await service.ChangeAsync(
                    new(body.RequestId, attractionId, body.IsActive, body.ExpectedVersion), context.RequestAborted);
                return result.Outcome switch
                {
                    MapAttractionLifecycleOutcome.Changed
                        or MapAttractionLifecycleOutcome.Unchanged
                        or MapAttractionLifecycleOutcome.ExistingAuthorized =>
                        Results.Ok(new
                        {
                            outcome = result.Outcome.ToString(),
                            attractionId = result.AttractionId,
                            isActive = result.IsActive,
                            version = result.Version
                        }),
                    MapAttractionLifecycleOutcome.Denied => Results.Forbid(),
                    MapAttractionLifecycleOutcome.Conflict => Results.Conflict(),
                    _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable)
                };
            })
                .WithName("HobbiesMapChangeAttractionLifecycleV1")
                .Produces(200)
                .ProducesProblem(400)
                .ProducesProblem(401)
                .ProducesProblem(403)
                .ProducesProblem(409)
                .ProducesProblem(503);
        }

        return app;
    }

    private sealed class FailClosedMapCameraProvenance : IMapCameraProvenance
    {
        public Task<DateTimeOffset?> VerifyCaptureAsync(
            MapMediaReservation reservation, VerifiedMapMedia media, CancellationToken cancellationToken) =>
            Task.FromResult<DateTimeOffset?>(null);
    }

    private sealed class DenyAllMapModerationEvidenceReader : IMapModerationEvidenceReader
    {
        public Task<VerifiedMapMedia?> InspectAsync(MapModerationItem item, CancellationToken cancellationToken) =>
            Task.FromResult<VerifiedMapMedia?>(null);
    }

    private sealed class MapOrphanCleanupHostedService(
        IServiceScopeFactory scopeFactory,
        TimeProvider clock,
        ILogger<MapOrphanCleanupHostedService> logger) : BackgroundService
    {
        private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var reconciler = scope.ServiceProvider.GetService<IMapOrphanCleanupBatchReconciler>();
                    if (reconciler is not null)
                        await reconciler.CleanDueOrphansAsync(50, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    logger.LogWarning(ex.GetType().Name + " during scheduled Hobbies Map orphan cleanup sweep.");
                }

                await Task.Delay(SweepInterval, clock, stoppingToken);
            }
        }
    }
}
