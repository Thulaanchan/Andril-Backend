using Andril.API.Integrations.Storage;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Common.DTOs;
using Andril.Common.Interfaces;
using Andril.Shared.Authentication;
using Microsoft.Extensions.Options;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.API.Extensions;

public static class AdditionalProfilePhotosRuntimeExtensions
{
    public const string ApprovedBucket = "andril-profile-additional-photos";

    private sealed record AdditionalPhotosRuntimeEnabled;

    public static IServiceCollection AddVerifiedAdditionalProfilePhotos(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("AdditionalProfilePhotos:Enabled"))
        {
            return services;
        }

        services.AddSingleton(new AdditionalPhotosRuntimeEnabled());
        services.Configure<SupabaseBucketStorageOptions>(
            "AdditionalProfilePhotos",
            configuration.GetSection("AdditionalProfilePhotos:Storage"));
        services.TryAddSupabasePrivateStorageClient();
        return services;
    }

    public static WebApplication MapVerifiedAdditionalProfilePhotos(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<AdditionalPhotosRuntimeEnabled>() is null)
        {
            return app;
        }

        var group = app.MapGroup("/api/v1/account/profiles/{module}/photos/additional")
            .RequireAuthorization()
            .WithTags("Additional Profile Photos");

        group.MapGet("/", async (
            string module,
            HttpContext context,
            ICurrentUser user,
            IOnboardingIdentity identity,
            IPrivateProfileService profiles,
            IAdditionalProfilePhotoRepository repository) =>
        {
            SetPrivateNoStore(context);
            var ct = context.RequestAborted;
            if (!TryValidateActorAndModule(user, identity, module, null, out var normModule, out var problem))
                return problem!;

            return await ExecuteProfileScopedAsync(profiles, normModule, async profile =>
            {
                var records = await repository.GetByProfileIdAsync(profile.ProfileId, ct);
                var slots = Enumerable.Range(AdditionalProfilePhotoRecord.MinSlotIndex, AdditionalProfilePhotoRecord.MaxSlotIndex)
                    .Select(idx => records.FirstOrDefault(r => r.SlotIndex == idx) is { } match
                        ? ToSlotDto(match)
                        : new AdditionalPhotoSlotDto(idx, null, false, null, null))
                    .ToList();
                return Results.Ok(new AdditionalPhotosListDto(profile.Module, AdditionalProfilePhotoRecord.MaxSlotIndex, slots));
            }, ct);
        })
            .WithName("AdditionalProfilePhotosListV1")
            .Produces<AdditionalPhotosListDto>()
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        group.MapGet("/{slotIndex:int}", async (
            string module,
            int slotIndex,
            HttpContext context,
            ICurrentUser user,
            IOnboardingIdentity identity,
            IPrivateProfileService profiles,
            IAdditionalProfilePhotoRepository repository) =>
        {
            SetPrivateNoStore(context);
            var ct = context.RequestAborted;
            if (!TryValidateActorAndModule(user, identity, module, slotIndex, out var normModule, out var problem))
                return problem!;

            return await ExecuteProfileScopedAsync(profiles, normModule, async profile =>
            {
                var record = await repository.GetByProfileAndSlotAsync(profile.ProfileId, slotIndex, ct);
                return record is null ? Results.NotFound() : Results.Ok(ToSlotDto(record));
            }, ct);
        })
            .WithName("AdditionalProfilePhotoGetSlotV1")
            .Produces<AdditionalPhotoSlotDto>()
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        group.MapGet("/{slotIndex:int}/content", async (
            string module,
            int slotIndex,
            HttpContext context,
            ICurrentUser user,
            IOnboardingIdentity identity,
            IPrivateProfileService profiles,
            IAdditionalProfilePhotoRepository repository,
            IOptionsMonitor<SupabaseBucketStorageOptions> storageOptions,
            ISupabasePrivateStorageClient storageClient) =>
        {
            SetPrivateNoStore(context);
            var ct = context.RequestAborted;
            if (!TryValidateActorAndModule(user, identity, module, slotIndex, out var normModule, out var problem))
                return problem!;

            var bucketConfig = storageOptions.Get("AdditionalProfilePhotos");
            if (!bucketConfig.TryResolveTrustedOrigin(ApprovedBucket, out var origin) || origin is null)
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Additional photo storage unconfigured.");

            return await ExecuteProfileScopedAsync(profiles, normModule, async profile =>
            {
                var record = await repository.GetByProfileAndSlotAsync(profile.ProfileId, slotIndex, ct);
                if (record is null)
                    return Results.NotFound();

                var read = await storageClient.ReadAsync(
                    origin,
                    bucketConfig.SecretKey!,
                    ApprovedBucket,
                    record.ObjectKey,
                    ProfilePhotoLimits.UploadBytes,
                    "image/jpeg",
                    ct);
                if (read.Status == StorageOperationStatus.NotFound)
                    return Results.NotFound();
                if (read.Status != StorageOperationStatus.Success)
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Additional photo unavailable.");

                return Results.File(read.Bytes, "image/jpeg");
            }, ct);
        })
            .WithName("AdditionalProfilePhotoGetContentV1")
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        group.MapPost("/{slotIndex:int}", async (
            string module,
            int slotIndex,
            HttpContext context,
            ICurrentUser user,
            IOnboardingIdentity identity,
            IAccountRepository accounts,
            IPrivateProfileService profiles,
            IAdditionalProfilePhotoRepository repository,
            IProfileImageInspector inspector,
            IOptionsMonitor<SupabaseBucketStorageOptions> storageOptions,
            ISupabasePrivateStorageClient storageClient,
            TimeProvider clock) =>
        {
            SetPrivateNoStore(context);
            var ct = context.RequestAborted;
            if (!TryValidateActorAndModule(user, identity, module, slotIndex, out var normModule, out var problem))
                return problem!;

            if (!inspector.IsApprovedAndConfigured)
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Image processing unavailable.");

            var bucketConfig = storageOptions.Get("AdditionalProfilePhotos");
            if (!bucketConfig.TryResolveTrustedOrigin(ApprovedBucket, out var origin) || origin is null)
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Additional photo storage unconfigured.");

            byte[] raw;
            try
            {
                raw = await ReadBoundedUploadAsync(context.Request.Body, ProfilePhotoLimits.UploadBytes, ct);
            }
            catch (PhotoUploadTooLargeException)
            {
                return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Photo exceeds size limit.");
            }
            catch (PhotoUploadInvalidException)
            {
                return Results.BadRequest();
            }

            SafeProfileImage normalized;
            try
            {
                normalized = await inspector.InspectAsync(raw, ct);
            }
            catch (PhotoDependencyException)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Image processing unavailable.");
            }
            catch (PhotoUploadInvalidException)
            {
                return Results.BadRequest();
            }

            PrivateProfileDto preflightProfile;
            try
            {
                preflightProfile = await profiles.GetAsync(normModule, ct);
            }
            catch (AccountAuthenticationRequiredException)
            {
                return Results.Unauthorized();
            }
            catch (Exception ex) when (ex is ProfileAccessDeniedException or ProfileMissingException or StarterModuleAccountMissingException)
            {
                return Results.Forbid();
            }
            catch (AccountStoreUnavailableException)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Additional photos unavailable.");
            }

            var uploadId = Guid.NewGuid();
            var objectKey = $"{normModule}/{preflightProfile.ProfileId:D}/slot-{slotIndex}/{uploadId:N}.jpg";
            var uploadOutcome = await storageClient.UploadAsync(
                origin,
                bucketConfig.SecretKey!,
                ApprovedBucket,
                objectKey,
                normalized.Bytes,
                "image/jpeg",
                ct);
            if (uploadOutcome.Status != StorageOperationStatus.Success)
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Additional photo storage failed.");

            string? priorObjectKeyToCleanup = null;
            IResult result;
            try
            {
                result = await ExecuteProfileScopedAsync(profiles, normModule, async authorizedProfile =>
                {
                    if (authorizedProfile.ProfileId != preflightProfile.ProfileId
                        || user.UserId is not Guid callerSubject
                        || !identity.IsConfirmedFor(callerSubject))
                    {
                        throw new ProfileAccessDeniedException();
                    }

                    var account = await accounts.FindBySubjectAsync(callerSubject, ct)
                        ?? throw new StarterModuleAccountMissingException();

                    var existing = await repository.GetByProfileAndSlotAsync(authorizedProfile.ProfileId, slotIndex, ct);
                    priorObjectKeyToCleanup = existing?.ObjectKey;

                    var record = AdditionalProfilePhotoRecord.Create(
                        authorizedProfile.ProfileId,
                        account.Id,
                        normModule,
                        slotIndex,
                        objectKey,
                        null,
                        "image/jpeg",
                        normalized.Bytes.Length,
                        clock.GetUtcNow());

                    var saved = await repository.UpsertSlotPhotoAsync(record, ct);
                    return Results.Ok(ToSlotDto(saved));
                }, ct);
            }
            catch
            {
                await storageClient.DeleteAsync(origin, bucketConfig.SecretKey!, ApprovedBucket, objectKey, CancellationToken.None);
                throw;
            }

            if (result is IStatusCodeHttpResult { StatusCode: >= 400 })
            {
                await storageClient.DeleteAsync(origin, bucketConfig.SecretKey!, ApprovedBucket, objectKey, CancellationToken.None);
                return result;
            }

            if (!string.IsNullOrWhiteSpace(priorObjectKeyToCleanup)
                && !string.Equals(priorObjectKeyToCleanup, objectKey, StringComparison.Ordinal))
            {
                await storageClient.DeleteAsync(origin, bucketConfig.SecretKey!, ApprovedBucket, priorObjectKeyToCleanup, CancellationToken.None);
            }

            return result;
        })
            .WithName("AdditionalProfilePhotoUploadSlotV1")
            .Produces<AdditionalPhotoSlotDto>()
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(413)
            .ProducesProblem(503);

        group.MapDelete("/{slotIndex:int}", async (
            string module,
            int slotIndex,
            HttpContext context,
            ICurrentUser user,
            IOnboardingIdentity identity,
            IPrivateProfileService profiles,
            IAdditionalProfilePhotoRepository repository,
            IOptionsMonitor<SupabaseBucketStorageOptions> storageOptions,
            ISupabasePrivateStorageClient storageClient) =>
        {
            SetPrivateNoStore(context);
            var ct = context.RequestAborted;
            if (!TryValidateActorAndModule(user, identity, module, slotIndex, out var normModule, out var problem))
                return problem!;

            string? deletedObjectKey = null;
            var outcome = await ExecuteProfileScopedAsync(profiles, normModule, async profile =>
            {
                var existing = await repository.GetByProfileAndSlotAsync(profile.ProfileId, slotIndex, ct);
                if (existing is null)
                    return Results.NotFound();

                var deleted = await repository.DeleteSlotPhotoAsync(profile.ProfileId, slotIndex, ct);
                if (!deleted)
                    return Results.NotFound();

                deletedObjectKey = existing.ObjectKey;
                return Results.NoContent();
            }, ct);

            if (!string.IsNullOrWhiteSpace(deletedObjectKey))
            {
                var bucketConfig = storageOptions.Get("AdditionalProfilePhotos");
                if (bucketConfig.TryResolveTrustedOrigin(ApprovedBucket, out var origin) && origin is not null)
                {
                    await storageClient.DeleteAsync(origin, bucketConfig.SecretKey!, ApprovedBucket, deletedObjectKey, CancellationToken.None);
                }
            }

            return outcome;
        })
            .WithName("AdditionalProfilePhotoDeleteSlotV1")
            .Produces(204)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        return app;
    }

    private static AdditionalPhotoSlotDto ToSlotDto(AdditionalProfilePhotoRecord record) => new(
        record.SlotIndex,
        record.Id,
        true,
        record.ObjectKey,
        record.UpdatedAtUtc);

    private static void SetPrivateNoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.Pragma = "no-cache";
    }

    private static bool TryValidateActorAndModule(
        ICurrentUser user,
        IOnboardingIdentity identity,
        string module,
        int? slotIndex,
        out string normalizedModule,
        out IResult? problem)
    {
        normalizedModule = string.Empty;
        if (!user.IsAuthenticated || user.UserId is not Guid subject || subject == Guid.Empty)
        {
            problem = Results.Unauthorized();
            return false;
        }
        if (!identity.IsConfirmedFor(subject))
        {
            problem = Results.Forbid();
            return false;
        }
        normalizedModule = module?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!ModuleNames.IsValid(normalizedModule))
        {
            problem = Results.BadRequest();
            return false;
        }
        if (slotIndex is < AdditionalProfilePhotoRecord.MinSlotIndex or > AdditionalProfilePhotoRecord.MaxSlotIndex)
        {
            problem = Results.BadRequest();
            return false;
        }
        problem = null;
        return true;
    }

    private static async Task<IResult> ExecuteProfileScopedAsync(
        IPrivateProfileService profiles,
        string module,
        Func<PrivateProfileDto, Task<IResult>> action,
        CancellationToken ct)
    {
        try
        {
            return await profiles.WithAuthorizedProfileAsync(module, action, ct);
        }
        catch (AccountAuthenticationRequiredException)
        {
            return Results.Unauthorized();
        }
        catch (Exception ex) when (ex is ProfileAccessDeniedException or ProfileMissingException or StarterModuleAccountMissingException)
        {
            return Results.Forbid();
        }
        catch (ProfileValidationException)
        {
            return Results.BadRequest();
        }
        catch (Exception ex) when (ex is AccountStoreUnavailableException or PhotoDependencyException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Additional photos unavailable.");
        }
    }

    private static async Task<byte[]> ReadBoundedUploadAsync(Stream body, int maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await body.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, maxBytes - buffer.Length + 1)), ct);
            if (read == 0) break;
            if (buffer.Length + read > maxBytes)
                throw new PhotoUploadTooLargeException();
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == 0)
            throw new PhotoUploadInvalidException();
        return buffer.ToArray();
    }
}

internal static class SupabaseStorageServiceCollectionExtensions
{
    internal static IServiceCollection TryAddSupabasePrivateStorageClient(this IServiceCollection services)
    {
        if (!services.Any(d => d.ServiceType == typeof(ISupabasePrivateStorageClient)))
        {
            services.AddHttpClient<ISupabasePrivateStorageClient, SupabasePrivateStorageClient>()
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    MaxResponseHeadersLength = 16
                })
                .RedactLoggedHeaders(_ => true)
                .RemoveAllLoggers();
        }
        return services;
    }
}
