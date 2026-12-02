using System.Text.Json;
using System.Text.Json.Serialization;
using Andril.API.Authorization.Hobbies;
using Andril.API.Integrations.Hobbies;
using Andril.API.Integrations.Storage;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Media;
using Andril.Hobbies.Services;
using Andril.Persistence.Configurations;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Hobbies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

public static class HobbiesGalleryRuntimeExtensions
{
    private sealed record GalleryRuntimeOptions(string RuntimeRole);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record UpdateGalleryTitlePayload(string? Title);

    public static IServiceCollection AddVerifiedHobbiesGallery(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Hobbies:Gallery:Enabled"))
        {
            return services;
        }

        var role = HobbiesRuntimeSqlSessionHelper.ValidateRuntimeRole(
            configuration["Hobbies:Gallery:RuntimeRole"], "Hobbies Gallery");
        var connectionString = HobbiesRuntimeSqlSessionHelper.ResolveConnectionString(
            configuration, "Hobbies:Gallery", "HobbiesGallery");

        services.AddHttpContextAccessor();
        services.AddSingleton(new GalleryRuntimeOptions(role));
        services.AddSingleton(sp => new HobbiesRlsTransactionInterceptor<HobbiesGalleryDbContext>(
            sp.GetRequiredService<IHttpContextAccessor>(), role));

        services.TryAddScoped<IHobbiesGalleryProfileAccessReader, AccountBackedHobbiesProfileAccessReader>();
        services.TryAddScoped<AccountBackedGalleryActorResolver>();
        services.AddDbContextFactory<HobbiesGalleryDbContext>((sp, options) =>
        {
            options.UseNpgsql(connectionString, HobbiesDatabaseOptions.ConfigureGalleryHistory);
            options.AddInterceptors(sp.GetRequiredService<HobbiesRlsTransactionInterceptor<HobbiesGalleryDbContext>>());
        }, ServiceLifetime.Scoped);
        services.AddScoped<IGalleryActorContext, HobbiesRequestActorState>();
        services.AddScoped<IGalleryRepository>(sp =>
            new GalleryRepository<HobbiesGalleryDbContext>(sp.GetRequiredService<HobbiesGalleryDbContext>()));
        services.AddScoped<IGalleryService, GalleryService>();

        services.AddScoped<IGalleryPageRepository>(sp =>
            (GalleryRepository<HobbiesGalleryDbContext>)sp.GetRequiredService<IGalleryRepository>());
        services.AddScoped<IGalleryLifecycleRepository>(sp =>
            (GalleryRepository<HobbiesGalleryDbContext>)sp.GetRequiredService<IGalleryRepository>());

        var galleryStorage = new SupabaseBucketStorageOptions();
        configuration.GetSection("Hobbies:Gallery:Storage").Bind(galleryStorage);
        if (galleryStorage.TryResolveTrustedOrigin(SupabaseGalleryPrivateObjectStorage.ApprovedBucket, out _))
        {
            services.Configure<SupabaseBucketStorageOptions>(
                SupabaseGalleryPrivateObjectStorage.OptionsName,
                configuration.GetSection("Hobbies:Gallery:Storage"));
            services.TryAddSupabasePrivateStorageClient();
            services.AddScoped<SupabaseGalleryPrivateObjectStorage>();
            services.AddScoped<IGalleryPrivateMediaAccessReader>(sp =>
                sp.GetRequiredService<SupabaseGalleryPrivateObjectStorage>());
            services.AddScoped<IGalleryPrivateObjectMutations>(sp =>
                sp.GetRequiredService<SupabaseGalleryPrivateObjectStorage>());
            services.AddScoped<IGalleryVersionedPrivateObjectReader>(sp =>
                sp.GetRequiredService<SupabaseGalleryPrivateObjectStorage>());
            services.AddSingleton(new GalleryJpegUploadValidator(10 * 1024 * 1024, 4096, 16_000_000L));
        }
        else
        {
            services.TryAddScoped<IGalleryPrivateMediaAccessReader, DenyAllGalleryPrivateMediaAccessReader>();
        }

        services.TryAddScoped<IGalleryOrphanQueueStore>(sp =>
            new PostgresGalleryOrphanQueueStore(
                sp.GetRequiredService<IDbContextFactory<HobbiesGalleryDbContext>>(),
                sp.GetRequiredService<TimeProvider>()));
        services.TryAddScoped<IGalleryOrphanCleanupBatchReconciler, GalleryOrphanCleanupBatchReconciler>();
        if (configuration.GetValue<bool>("Hobbies:Gallery:EnableOrphanCleanup"))
        {
            services.AddHostedService<GalleryOrphanCleanupHostedService>();
        }

        return services;
    }

    public static WebApplication MapVerifiedHobbiesGallery(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<GalleryRuntimeOptions>() is null)
        {
            return app;
        }

        var group = app.MapGroup("/api/v1/hobbies/gallery")
            .RequireAuthorization()
            .WithTags("Hobbies Gallery");

        group.MapGet("/", (
            HttpContext context,
            HobbiesGalleryDbContext db,
            IGalleryActorContext actors,
            IGalleryService gallery) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: false,
                async (_, ct) => Results.Ok(await gallery.GetMineAsync(ct))))
            .WithName("HobbiesGalleryListV1")
            .Produces<IReadOnlyList<Hobbies.DTOs.GalleryPhotoDto>>()
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapGet("/{mediaId:guid}", (
            Guid mediaId,
            HttpContext context,
            HobbiesGalleryDbContext db,
            IGalleryActorContext actors,
            IGalleryService gallery) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: false,
                async (_, ct) =>
                {
                    var photo = await gallery.GetMineByIdAsync(mediaId, ct);
                    return photo is null ? Results.NotFound() : Results.Ok(photo);
                }))
            .WithName("HobbiesGalleryGetByIdV1")
            .Produces<Hobbies.DTOs.GalleryPhotoDto>()
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        group.MapPatch("/{mediaId:guid}/title", async (
            Guid mediaId,
            HttpContext context,
            HobbiesGalleryDbContext db,
            IGalleryActorContext actors,
            IGalleryService gallery) =>
        {
            UpdateGalleryTitlePayload? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<UpdateGalleryTitlePayload>(context.RequestAborted);
            }
            catch (JsonException)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            if (body is null || string.IsNullOrWhiteSpace(body.Title))
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            return await HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: true,
                async (_, ct) => await gallery.UpdateTitleAsync(mediaId, body.Title, ct)
                    ? Results.NoContent()
                    : Results.NotFound());
        })
            .WithName("HobbiesGalleryUpdateTitleV1")
            .Produces(204)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        group.MapPut("/{mediaId:guid}/cover", (
            Guid mediaId,
            HttpContext context,
            IGalleryActorContext actors,
            IGalleryRepository repository) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors,
                async (ownerProfileId, ct) =>
                {
                    if (mediaId == Guid.Empty)
                        return Results.BadRequest();

                    return await repository.SetCoverAsync(mediaId, ownerProfileId, ct)
                        ? Results.NoContent()
                        : Results.NotFound();
                }))
            .WithName("HobbiesGallerySelectCoverV1")
            .Produces(204)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        group.MapDelete("/{mediaId:guid}", (
            Guid mediaId,
            HttpContext context,
            IDbContextFactory<HobbiesGalleryDbContext> contexts,
            IGalleryActorContext actors,
            IGalleryLifecycleRepository lifecycle,
            TimeProvider clock) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors,
                async (ownerProfileId, ct) =>
                {
                    if (mediaId == Guid.Empty)
                        return Results.BadRequest();

                    var outcome = await lifecycle.DeleteOwnedAsync(
                        mediaId,
                        ownerProfileId,
                        async innerCt =>
                        {
                            var latest = await HobbiesRuntimeSqlSessionHelper.ResolveAndBindActorAsync(context, actors, innerCt);
                            return latest is { IsActive: true, Module: "Hobbies" } && latest.ModuleProfileId == ownerProfileId;
                        },
                        ct);

                    if (outcome == GalleryLogicalDeleteOutcome.Deleted)
                    {
                        var storage = context.RequestServices.GetService<SupabaseGalleryPrivateObjectStorage>();
                        var orphanQueue = context.RequestServices.GetService<IGalleryOrphanQueueStore>();
                        var tombstone = await new PostgresGalleryUploadOperations(contexts, ownerProfileId, clock)
                            .FindOwnedTombstoneAsync(mediaId, ownerProfileId, ct);
                        if (tombstone is not null)
                        {
                            var deletedFromStorage = storage is not null
                                && await storage.DeleteObjectBestEffortAsync(tombstone.Binding.Object.StorageObjectKey, ct);
                            if (!deletedFromStorage && orphanQueue is not null)
                            {
                                await orphanQueue.EnqueueOrphanAsync(
                                    ownerProfileId,
                                    mediaId,
                                    tombstone.Binding.Object.StorageObjectKey,
                                    "deleted_media",
                                    ct);
                            }
                        }
                    }

                    return outcome switch
                    {
                        GalleryLogicalDeleteOutcome.Deleted => Results.NoContent(),
                        GalleryLogicalDeleteOutcome.SelectedCover => Results.Conflict(),
                        GalleryLogicalDeleteOutcome.Denied => Results.Forbid(),
                        _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable)
                    };
                }))
            .WithName("HobbiesGalleryDeleteMediaV1")
            .Produces(204)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(409)
            .ProducesProblem(503);

        group.MapGet("/{mediaId:guid}/access", (
            Guid mediaId,
            HttpContext context,
            HobbiesGalleryDbContext db,
            IGalleryActorContext actors,
            IGalleryPrivateMediaAccessReader reader) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteAuthorizedAsync(
                context, db, actors, commitTransaction: false,
                async (_, ct) =>
                {
                    if (mediaId == Guid.Empty)
                        return Results.BadRequest();

                    var grant = await reader.FindAuthorizedAsync(mediaId, ct);
                    return grant is null
                        ? Results.Forbid()
                        : Results.Ok(new { mediaId, signedUrl = grant.SignedUrl.ToString(), expiresAtUtc = grant.ExpiresAtUtc });
                }))
            .WithName("HobbiesGalleryMediaAccessV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapPost("/photos", (
            HttpContext context,
            IDbContextFactory<HobbiesGalleryDbContext> contexts,
            IGalleryActorContext actors,
            TimeProvider clock) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors,
                async (ownerProfileId, ct) =>
                {
                    var validator = context.RequestServices.GetService<GalleryJpegUploadValidator>();
                    var mutations = context.RequestServices.GetService<IGalleryPrivateObjectMutations>();
                    if (validator is null || mutations is null)
                    {
                        return Results.Problem(
                            statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "Gallery private storage is not configured.");
                    }

                    if (!context.Request.Headers.TryGetValue("Idempotency-Key", out var keys) || keys.Count != 1
                        || !Guid.TryParseExact(keys[0], "D", out var operationId) || operationId == Guid.Empty)
                    {
                        return Results.BadRequest();
                    }

                    var validated = await validator.ValidateAsync(context.Request.Body, context.Request.ContentType, ct);
                    if (validated is null)
                        return Results.BadRequest();

                    var ops = new PostgresGalleryUploadOperations(contexts, ownerProfileId, clock);
                    var intent = new GalleryUploadIntent(operationId, ownerProfileId, validated.Sha256);
                    var reservation = await ops.ReserveAsync(intent, ct);
                    if (reservation.State == GalleryUploadReservationState.Conflict || reservation.Binding is not { } binding)
                        return Results.Conflict();

                    var evidence = reservation.State switch
                    {
                        GalleryUploadReservationState.Create => await mutations.CreateOnlyAsync(binding, validated.Bytes, ct),
                        GalleryUploadReservationState.Inspect => await mutations.InspectAsync(binding, ct),
                        GalleryUploadReservationState.Completed => reservation.Completed,
                        _ => null
                    };
                    if (evidence is null || !evidence.Matches(binding))
                        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Gallery upload verification pending.");

                    if (reservation.State != GalleryUploadReservationState.Completed)
                    {
                        var committed = await ops.CompleteAsync(
                            evidence,
                            async innerCt =>
                            {
                                var latest = await HobbiesRuntimeSqlSessionHelper.ResolveAndBindActorAsync(context, actors, innerCt);
                                return latest is { IsActive: true, Module: "Hobbies" } && latest.ModuleProfileId == ownerProfileId;
                            },
                            ct);
                        if (!committed)
                            return Results.Forbid();
                    }

                    return Results.Ok(new { mediaId = binding.Object.MediaId });
                }))
            .WithName("HobbiesGalleryUploadPhotoV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(409)
            .ProducesProblem(503);

        group.MapPut("/{mediaId:guid}/replace", (
            Guid mediaId,
            HttpContext context,
            IDbContextFactory<HobbiesGalleryDbContext> contexts,
            IGalleryActorContext actors,
            IGalleryRepository repository,
            IGalleryLifecycleRepository lifecycle,
            TimeProvider clock) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors,
                async (ownerProfileId, ct) =>
                {
                    if (mediaId == Guid.Empty)
                        return Results.BadRequest();

                    var validator = context.RequestServices.GetService<GalleryJpegUploadValidator>();
                    var mutations = context.RequestServices.GetService<IGalleryPrivateObjectMutations>();
                    var storage = context.RequestServices.GetService<SupabaseGalleryPrivateObjectStorage>();
                    var orphanQueue = context.RequestServices.GetService<IGalleryOrphanQueueStore>();
                    if (validator is null || mutations is null)
                    {
                        return Results.Problem(
                            statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "Gallery private storage is not configured.");
                    }

                    if (!context.Request.Headers.TryGetValue("Idempotency-Key", out var keys) || keys.Count != 1
                        || !Guid.TryParseExact(keys[0], "D", out var operationId) || operationId == Guid.Empty)
                    {
                        return Results.BadRequest();
                    }

                    var validated = await validator.ValidateAsync(context.Request.Body, context.Request.ContentType, ct);
                    if (validated is null)
                        return Results.BadRequest();

                    string? priorKey;
                    var wasCover = false;
                    await using (var readDb = await contexts.CreateDbContextAsync(ct))
                    await using (var readTx = await readDb.Database.BeginTransactionAsync(ct))
                    {
                        await readDb.Database.ExecuteSqlInterpolatedAsync($"""
                            SELECT set_config('andril.hobbies_profile', {ownerProfileId.ToString("D")}, true)
                            """, ct);
                        priorKey = await readDb.GalleryMedia.AsNoTracking()
                            .Where(x => x.Id == mediaId && x.OwnerModuleProfileId == ownerProfileId && !x.IsDeleted)
                            .Select(x => x.StorageObjectKey)
                            .SingleOrDefaultAsync(ct);
                        if (!string.IsNullOrWhiteSpace(priorKey))
                        {
                            wasCover = await readDb.GalleryPreferences.AsNoTracking()
                                .AnyAsync(p => p.OwnerModuleProfileId == ownerProfileId && p.CoverMediaId == mediaId, ct);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(priorKey))
                        return Results.NotFound();

                    var ops = new PostgresGalleryUploadOperations(contexts, ownerProfileId, clock);
                    var reservation = await ops.ReserveAsync(new GalleryUploadIntent(operationId, ownerProfileId, validated.Sha256), ct);
                    if (reservation.State == GalleryUploadReservationState.Conflict || reservation.Binding is not { } binding)
                        return Results.Conflict();

                    var evidence = reservation.State switch
                    {
                        GalleryUploadReservationState.Create => await mutations.CreateOnlyAsync(binding, validated.Bytes, ct),
                        GalleryUploadReservationState.Inspect => await mutations.InspectAsync(binding, ct),
                        GalleryUploadReservationState.Completed => reservation.Completed,
                        _ => null
                    };
                    if (evidence is null || !evidence.Matches(binding))
                        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Gallery replacement verification pending.");

                    if (reservation.State != GalleryUploadReservationState.Completed)
                    {
                        var committed = await ops.CompleteAsync(
                            evidence,
                            async innerCt =>
                            {
                                var latest = await HobbiesRuntimeSqlSessionHelper.ResolveAndBindActorAsync(context, actors, innerCt);
                                return latest is { IsActive: true, Module: "Hobbies" } && latest.ModuleProfileId == ownerProfileId;
                            },
                            ct);
                        if (!committed)
                            return Results.Forbid();
                    }

                    if (wasCover)
                    {
                        await repository.SetCoverAsync(binding.Object.MediaId, ownerProfileId, ct);
                    }

                    var deleteOutcome = await lifecycle.DeleteOwnedAsync(
                        mediaId,
                        ownerProfileId,
                        async innerCt =>
                        {
                            var latest = await HobbiesRuntimeSqlSessionHelper.ResolveAndBindActorAsync(context, actors, innerCt);
                            return latest is { IsActive: true, Module: "Hobbies" } && latest.ModuleProfileId == ownerProfileId;
                        },
                        ct);
                    if (deleteOutcome != GalleryLogicalDeleteOutcome.Deleted)
                        return Results.Conflict();

                    if (!string.Equals(priorKey, binding.Object.StorageObjectKey, StringComparison.Ordinal))
                    {
                        var cleanedPrior = storage is not null && await storage.DeleteObjectBestEffortAsync(priorKey, ct);
                        if (!cleanedPrior && orphanQueue is not null)
                        {
                            await orphanQueue.EnqueueOrphanAsync(ownerProfileId, mediaId, priorKey, "replaced_media", ct);
                        }
                    }

                    return Results.Ok(new { replacedMediaId = mediaId, mediaId = binding.Object.MediaId, storageObjectKey = binding.Object.StorageObjectKey });
                }))
            .WithName("HobbiesGalleryReplaceMediaV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(409)
            .ProducesProblem(503);

        return app;
    }

    internal interface IGalleryOrphanCleanupBatchReconciler
    {
        Task<int> ReconcileDueOrphansAsync(int maxCandidates, CancellationToken cancellationToken);
    }

    private sealed class GalleryOrphanCleanupBatchReconciler(
        IGalleryOrphanQueueStore queue,
        SupabaseGalleryPrivateObjectStorage? storage = null) : IGalleryOrphanCleanupBatchReconciler
    {
        public async Task<int> ReconcileDueOrphansAsync(int maxCandidates, CancellationToken cancellationToken)
        {
            if (storage is null || maxCandidates < 1)
                return 0;

            var claimId = Guid.NewGuid();
            var claimed = await queue.ClaimDueOrphansAsync(maxCandidates, claimId, cancellationToken);
            var completed = 0;
            foreach (var item in claimed)
            {
                if (await storage.DeleteObjectBestEffortAsync(item.StorageObjectKey, cancellationToken)
                    && await queue.CompleteOrphanAsync(item.Id, claimId, cancellationToken))
                {
                    completed++;
                }
            }

            return completed;
        }
    }

    private sealed class GalleryOrphanCleanupHostedService(
        IServiceScopeFactory scopeFactory,
        TimeProvider clock,
        ILogger<GalleryOrphanCleanupHostedService> logger) : BackgroundService
    {
        private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var reconciler = scope.ServiceProvider.GetService<IGalleryOrphanCleanupBatchReconciler>();
                    if (reconciler is not null)
                        await reconciler.ReconcileDueOrphansAsync(50, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    logger.LogWarning(ex.GetType().Name + " during scheduled Hobbies Gallery orphan cleanup sweep.");
                }

                await Task.Delay(SweepInterval, clock, stoppingToken);
            }
        }
    }
}
