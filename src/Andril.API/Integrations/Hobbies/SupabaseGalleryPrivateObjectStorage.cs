using Andril.API.Authorization.Hobbies;
using Andril.API.Integrations.Storage;
using Andril.Hobbies.Interfaces;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Andril.API.Integrations.Hobbies;

internal sealed class SupabaseGalleryPrivateObjectStorage(
    ISupabasePrivateStorageClient client,
    IOptionsMonitor<SupabaseBucketStorageOptions> optionsMonitor,
    HobbiesGalleryDbContext db,
    IGalleryActorContext actors,
    TimeProvider clock)
    : IGalleryPrivateMediaAccessReader, IGalleryPrivateObjectMutations, IGalleryVersionedPrivateObjectReader
{
    public const string ApprovedBucket = "hobbies-gallery-private";
    public const string OptionsName = "HobbiesGallery";
    private const int SignedUrlLifetimeSeconds = 60;
    private const int MaxGalleryPhotoBytes = 10 * 1024 * 1024;

    public async Task<GalleryPrivateMediaAccess?> FindAuthorizedAsync(
        Guid mediaId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var actor = actors.Current;
        if (mediaId == Guid.Empty || actor is null || !actor.IsActive || actor.ModuleProfileId == Guid.Empty
            || !string.Equals(actor.Module, "Hobbies", StringComparison.Ordinal))
        {
            return null;
        }

        var options = optionsMonitor.Get(OptionsName);
        if (!options.TryResolveTrustedOrigin(ApprovedBucket, out var origin) || origin is null)
            return null;

        var media = await db.GalleryMedia.AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.Id == mediaId && x.OwnerModuleProfileId == actor.ModuleProfileId
                    && x.Module == "Hobbies" && x.IsPrivate && !x.IsDeleted,
                cancellationToken);
        if (media is null || string.IsNullOrWhiteSpace(media.StorageObjectKey))
            return null;

        var signed = await client.CreateSignedDownloadUrlAsync(
            origin,
            options.SecretKey!,
            ApprovedBucket,
            media.StorageObjectKey,
            SignedUrlLifetimeSeconds,
            clock.GetUtcNow(),
            cancellationToken);
        return signed.Status == StorageOperationStatus.Success && signed.SignedUrl is not null && signed.ExpiresAtUtc is not null
            ? new GalleryPrivateMediaAccess(signed.SignedUrl, signed.ExpiresAtUtc.Value)
            : null;
    }

    public async Task<GalleryUploadObject?> CreateOnlyAsync(
        GalleryUploadBinding binding,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!binding.Matches(binding.Intent) || content.IsEmpty)
            return null;

        var options = optionsMonitor.Get(OptionsName);
        if (!options.TryResolveTrustedOrigin(ApprovedBucket, out var origin) || origin is null)
            return null;

        var uploaded = await client.UploadAsync(
            origin,
            options.SecretKey!,
            ApprovedBucket,
            binding.Object.StorageObjectKey,
            content,
            "image/jpeg",
            cancellationToken);

        if (uploaded.Status == StorageOperationStatus.Success)
            return await InspectAsync(binding, cancellationToken);
        if (uploaded.Status == StorageOperationStatus.Conflict)
            return await InspectAsync(binding, cancellationToken);
        return null;
    }

    public async Task<GalleryUploadObject?> InspectAsync(
        GalleryUploadBinding binding,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!binding.Matches(binding.Intent))
            return null;

        var options = optionsMonitor.Get(OptionsName);
        if (!options.TryResolveTrustedOrigin(ApprovedBucket, out var origin) || origin is null)
            return null;

        var read = await client.ReadAsync(
            origin,
            options.SecretKey!,
            ApprovedBucket,
            binding.Object.StorageObjectKey,
            MaxGalleryPhotoBytes,
            "image/jpeg",
            cancellationToken);
        if (read.Status != StorageOperationStatus.Success
            || !string.Equals(read.Sha256Hex, binding.Intent.Sha256, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(read.Version))
        {
            return null;
        }

        return new GalleryUploadObject(binding, read.Version);
    }

    public async Task<GalleryVersionedPrivateObject?> FindAuthorizedAsync(
        GalleryPrivateObjectEvidence binding,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var actor = actors.Current;
        if (actor is null || !actor.IsActive || binding.OwnerModuleProfileId != actor.ModuleProfileId
            || string.IsNullOrWhiteSpace(binding.ProviderGeneration))
        {
            return null;
        }

        var options = optionsMonitor.Get(OptionsName);
        if (!options.TryResolveTrustedOrigin(ApprovedBucket, out var origin) || origin is null)
            return null;

        var read = await client.ReadAsync(
            origin,
            options.SecretKey!,
            ApprovedBucket,
            binding.StorageObjectKey,
            MaxGalleryPhotoBytes,
            "image/jpeg",
            cancellationToken);
        if (read.Status != StorageOperationStatus.Success
            || !string.Equals(read.Version, binding.ProviderGeneration, StringComparison.Ordinal))
        {
            return null;
        }

        return new GalleryVersionedPrivateObject(binding, read.Version!);
    }

    public async Task<GalleryPrivateObjectContent?> ReadBoundedAsync(
        GalleryVersionedPrivateObject expected,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumBytes < 1)
            return null;

        var options = optionsMonitor.Get(OptionsName);
        if (!options.TryResolveTrustedOrigin(ApprovedBucket, out var origin) || origin is null)
            return null;

        var read = await client.ReadAsync(
            origin,
            options.SecretKey!,
            ApprovedBucket,
            expected.Binding.StorageObjectKey,
            maximumBytes,
            "image/jpeg",
            cancellationToken);
        if (read.Status != StorageOperationStatus.Success
            || !string.Equals(read.Version, expected.Version, StringComparison.Ordinal))
        {
            return null;
        }

        return new GalleryPrivateObjectContent(expected, read.Bytes);
    }

    internal async Task<bool> DeleteObjectBestEffortAsync(string objectKey, CancellationToken cancellationToken)
    {
        var options = optionsMonitor.Get(OptionsName);
        if (!options.TryResolveTrustedOrigin(ApprovedBucket, out var origin) || origin is null)
            return false;

        var status = await client.DeleteAsync(origin, options.SecretKey!, ApprovedBucket, objectKey, cancellationToken);
        return status is StorageOperationStatus.Success or StorageOperationStatus.NotFound;
    }
}
