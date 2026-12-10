using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Andril.API.Integrations.Storage;

public sealed class SupabaseBucketStorageOptions
{
    public string BucketName { get; init; } = string.Empty;
    public string? ProjectUrl { get; init; }
    public string? SecretKey { get; init; }

    internal bool TryResolveTrustedOrigin(string expectedBucket, out Uri? origin)
    {
        origin = null;
        if (string.IsNullOrWhiteSpace(expectedBucket)
            || !string.Equals(BucketName?.Trim(), expectedBucket, StringComparison.Ordinal)
            || !HasValidSecretKey(SecretKey)
            || !IsTrustedOrigin(ProjectUrl, out var parsed)
            || parsed is null)
        {
            return false;
        }

        origin = parsed;
        return true;
    }

    internal static bool HasValidSecretKey(string? secretKey) =>
        secretKey is { Length: > 10 and <= 512 } key
        && key.StartsWith("sb_secret_", StringComparison.Ordinal)
        && !key.Skip(10).Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not '_' and not '-');

    internal static bool IsTrustedOrigin(string? projectUrl, out Uri? origin)
    {
        origin = null;
        if (!Uri.TryCreate(projectUrl, UriKind.Absolute, out var parsed)
            || !IsTrustedOriginUri(parsed))
        {
            return false;
        }

        origin = parsed;
        return true;
    }

    internal static bool IsTrustedOriginUri(Uri? parsed)
    {
        if (parsed is null
            || !parsed.IsAbsoluteUri
            || parsed.Scheme != Uri.UriSchemeHttps
            || !parsed.IsDefaultPort
            || parsed.UserInfo.Length != 0
            || parsed.AbsolutePath != "/"
            || parsed.Query.Length != 0
            || parsed.Fragment.Length != 0)
        {
            return false;
        }

        const string suffix = ".supabase.co";
        var host = parsed.IdnHost;
        if (!host.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        var project = host[..^suffix.Length];
        return project.Length is > 0 and <= 63 && !project.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '-');
    }

    public override string ToString() =>
        $"SupabaseBucketStorageOptions(BucketName={BucketName}, HasOrigin={!string.IsNullOrWhiteSpace(ProjectUrl)}, HasSecret={!string.IsNullOrWhiteSpace(SecretKey)})";
}

internal sealed record StorageBucketReadinessStatus(
    string BucketName,
    string FeatureFlag,
    bool Enabled,
    bool StorageConfigured,
    string ReadinessState,
    string BlockingReason);

internal sealed record StorageReadinessReport(
    bool AllEnabledReady,
    IReadOnlyList<StorageBucketReadinessStatus> Buckets);

internal static class StorageReadinessInspector
{
    internal static StorageReadinessReport Inspect(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var profilePhotoOptions = new Configuration.ProfilePhotoOptions();
        configuration.GetSection("ProfilePhotos").Bind(profilePhotoOptions);
        var profileStatus = BuildProfilePhotoStatus(profilePhotoOptions);

        var buckets = new List<StorageBucketReadinessStatus>
        {
            profileStatus,
            InspectBucket(configuration, "andril-profile-additional-photos", "AdditionalProfilePhotos:Enabled", "AdditionalProfilePhotos:Storage"),
            InspectBucket(configuration, "hobbies-gallery-private", "Hobbies:Gallery:Enabled", "Hobbies:Gallery:Storage"),
            InspectBucket(configuration, "hobbies-map-private", "Hobbies:Map:Enabled", "Hobbies:Map:Storage")
        };

        var allEnabledReady = buckets.All(b => !b.Enabled || b.StorageConfigured && string.Equals(b.ReadinessState, "ready", StringComparison.Ordinal));
        return new StorageReadinessReport(allEnabledReady, buckets);
    }

    private static StorageBucketReadinessStatus BuildProfilePhotoStatus(Configuration.ProfilePhotoOptions options)
    {
        if (!options.Enabled)
            return new(Configuration.ProfilePhotoOptions.ApprovedBucket, "ProfilePhotos:Enabled", false, false, "disabled_fail_closed", "feature_disabled");

        if (!options.HasApprovedLimits())
            return new(Configuration.ProfilePhotoOptions.ApprovedBucket, "ProfilePhotos:Enabled", true, false, "invalid_limits", "unapproved_photo_limits");

        var configured = options.Storage.TrustedOrigin() is not null;
        return new(
            Configuration.ProfilePhotoOptions.ApprovedBucket,
            "ProfilePhotos:Enabled",
            true,
            configured,
            configured ? "ready" : "fail_closed_unconfigured",
            configured ? "none" : "missing_supabase_storage_credentials");
    }

    private static StorageBucketReadinessStatus InspectBucket(
        IConfiguration configuration,
        string expectedBucket,
        string enabledKey,
        string storageSection)
    {
        var enabled = configuration.GetValue<bool>(enabledKey);
        if (!enabled)
            return new(expectedBucket, enabledKey, false, false, "disabled_fail_closed", "feature_disabled");

        var storage = new SupabaseBucketStorageOptions();
        configuration.GetSection(storageSection).Bind(storage);
        var configured = storage.TryResolveTrustedOrigin(expectedBucket, out _);
        return new(
            expectedBucket,
            enabledKey,
            true,
            configured,
            configured ? "ready" : "fail_closed_unconfigured",
            configured ? "none" : "missing_supabase_storage_credentials");
    }
}

internal enum StorageOperationStatus
{
    Success = 0,
    Conflict = 1,
    NotFound = 2,
    InvalidInput = 3,
    Unauthorized = 4,
    Forbidden = 5,
    RateLimited = 6,
    TransientFailure = 7,
    Ambiguous = 8,
    IntegrityFailure = 9
}

internal sealed record StorageUploadResult(StorageOperationStatus Status, string? Version = null);

internal sealed record StorageReadResult(
    StorageOperationStatus Status,
    byte[] Bytes = null!,
    string? Sha256Hex = null,
    string? Version = null);

internal sealed record StorageSignedUrlResult(
    StorageOperationStatus Status,
    Uri? SignedUrl = null,
    DateTimeOffset? ExpiresAtUtc = null);

internal interface ISupabasePrivateStorageClient
{
    Task<StorageUploadResult> UploadAsync(
        Uri origin,
        string secretKey,
        string bucket,
        string objectKey,
        ReadOnlyMemory<byte> bytes,
        string contentType,
        CancellationToken cancellationToken);

    Task<StorageReadResult> ReadAsync(
        Uri origin,
        string secretKey,
        string bucket,
        string objectKey,
        int maximumBytes,
        string expectedContentType,
        CancellationToken cancellationToken);

    Task<StorageOperationStatus> DeleteAsync(
        Uri origin,
        string secretKey,
        string bucket,
        string objectKey,
        CancellationToken cancellationToken);

    Task<StorageSignedUrlResult> CreateSignedDownloadUrlAsync(
        Uri origin,
        string secretKey,
        string bucket,
        string objectKey,
        int expiresInSeconds,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

internal sealed class SupabasePrivateStorageClient(HttpClient client) : ISupabasePrivateStorageClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    public async Task<StorageUploadResult> UploadAsync(
        Uri origin,
        string secretKey,
        string bucket,
        string objectKey,
        ReadOnlyMemory<byte> bytes,
        string contentType,
        CancellationToken cancellationToken)
    {
        if (!TryBuildObjectUri(origin, bucket, objectKey, out var uri)
            || !SupabaseBucketStorageOptions.HasValidSecretKey(secretKey)
            || bytes.IsEmpty)
            return new(StorageOperationStatus.InvalidInput);

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Add("apikey", secretKey);
        request.Headers.Add("x-upsert", "false");
        request.Headers.CacheControl = new() { NoStore = true };
        request.Content = new ByteArrayContent(bytes.ToArray());
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeout);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.IsSuccessStatusCode)
            {
                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
                    return new(StorageOperationStatus.Ambiguous);
                var etag = response.Headers.ETag is { IsWeak: false, Tag.Length: > 2 } tag ? tag.Tag : null;
                return new(StorageOperationStatus.Success, etag);
            }

            return new(await ClassifyFailureAsync(HttpMethod.Post, response, deadline.Token));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(StorageOperationStatus.Ambiguous);
        }
    }

    public async Task<StorageReadResult> ReadAsync(
        Uri origin,
        string secretKey,
        string bucket,
        string objectKey,
        int maximumBytes,
        string expectedContentType,
        CancellationToken cancellationToken)
    {
        if (!TryBuildObjectUri(origin, bucket, objectKey, out var uri)
            || !SupabaseBucketStorageOptions.HasValidSecretKey(secretKey)
            || maximumBytes < 1)
            return new(StorageOperationStatus.InvalidInput);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("apikey", secretKey);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeout);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
                return new(await ClassifyFailureAsync(HttpMethod.Get, response, deadline.Token));

            if (response.StatusCode != HttpStatusCode.OK
                || !string.Equals(response.Content.Headers.ContentType?.MediaType, expectedContentType, StringComparison.OrdinalIgnoreCase)
                || response.Content.Headers.ContentEncoding.Count != 0
                || (response.Content.Headers.ContentLength is long declaredLength && declaredLength > maximumBytes))
            {
                return new(StorageOperationStatus.IntegrityFailure);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, deadline.Token)) != 0)
            {
                if (buffer.Length + read > maximumBytes)
                    return new(StorageOperationStatus.IntegrityFailure);
                buffer.Write(chunk, 0, read);
            }

            var bytes = buffer.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var etag = response.Headers.ETag is { IsWeak: false, Tag.Length: > 2 } tag ? tag.Tag : null;
            return new(StorageOperationStatus.Success, bytes, hash, etag);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(StorageOperationStatus.TransientFailure);
        }
    }

    public async Task<StorageOperationStatus> DeleteAsync(
        Uri origin,
        string secretKey,
        string bucket,
        string objectKey,
        CancellationToken cancellationToken)
    {
        if (!TryBuildObjectUri(origin, bucket, objectKey, out var uri)
            || !SupabaseBucketStorageOptions.HasValidSecretKey(secretKey))
            return StorageOperationStatus.InvalidInput;

        using var request = new HttpRequestMessage(HttpMethod.Delete, uri);
        request.Headers.Add("apikey", secretKey);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeout);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.IsSuccessStatusCode)
                return response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent
                    ? StorageOperationStatus.Success
                    : StorageOperationStatus.Ambiguous;

            return await ClassifyFailureAsync(HttpMethod.Delete, response, deadline.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return StorageOperationStatus.Ambiguous;
        }
    }

    public async Task<StorageSignedUrlResult> CreateSignedDownloadUrlAsync(
        Uri origin,
        string secretKey,
        string bucket,
        string objectKey,
        int expiresInSeconds,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (!SupabaseBucketStorageOptions.IsTrustedOriginUri(origin)
            || !ValidPathSegment(bucket)
            || !ValidObjectKey(objectKey)
            || !SupabaseBucketStorageOptions.HasValidSecretKey(secretKey)
            || expiresInSeconds is < 1 or > 300)
            return new(StorageOperationStatus.InvalidInput);

        var endpoint = new Uri(origin, $"/storage/v1/object/sign/{bucket}/{objectKey}");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Add("apikey", secretKey);
        request.Content = JsonContent.Create(new { expiresIn = expiresInSeconds });

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeout);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
                return new(await ClassifyFailureAsync(HttpMethod.Get, response, deadline.Token));

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
            if (!doc.RootElement.TryGetProperty("signedURL", out var urlProp)
                && !doc.RootElement.TryGetProperty("signedUrl", out urlProp))
            {
                return new(StorageOperationStatus.IntegrityFailure);
            }

            var raw = urlProp.GetString();
            if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(origin, raw, out var signedUri))
                return new(StorageOperationStatus.IntegrityFailure);

            // Prevent external host redirect / SSRF by pinning strictly to trusted origin.
            if (!string.Equals(signedUri.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(signedUri.Authority, origin.Authority, StringComparison.OrdinalIgnoreCase))
            {
                return new(StorageOperationStatus.IntegrityFailure);
            }

            return new(StorageOperationStatus.Success, signedUri, nowUtc.ToUniversalTime().AddSeconds(expiresInSeconds));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(StorageOperationStatus.TransientFailure);
        }
    }

    private static bool TryBuildObjectUri(Uri origin, string bucket, string objectKey, out Uri? uri)
    {
        uri = null;
        if (!SupabaseBucketStorageOptions.IsTrustedOriginUri(origin) || !ValidPathSegment(bucket) || !ValidObjectKey(objectKey))
            return false;

        uri = new Uri(origin, $"/storage/v1/object/{bucket}/{objectKey}");
        return true;
    }

    private static bool ValidPathSegment(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 128
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.');

    internal static bool ValidObjectKey(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || value.StartsWith('/') || value.EndsWith('/') || value.Contains("..", StringComparison.Ordinal))
            return false;

        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '/' and not '-' and not '_' and not '.')
                return false;
        }
        return true;
    }

    private static async Task<StorageOperationStatus> ClassifyFailureAsync(
        HttpMethod method, HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (status >= 500 || status == 408)
            return method == HttpMethod.Get ? StorageOperationStatus.TransientFailure : StorageOperationStatus.Ambiguous;
        if (status == 401) return StorageOperationStatus.Unauthorized;
        if (status == 403) return StorageOperationStatus.Forbidden;
        if (status == 429) return StorageOperationStatus.RateLimited;
        if (status == 423 || status is >= 300 and < 400) return StorageOperationStatus.TransientFailure;
        if (method == HttpMethod.Post && status == 409) return StorageOperationStatus.Conflict;
        if (method == HttpMethod.Post && status is 413 or 415) return StorageOperationStatus.InvalidInput;
        if (status is not (400 or 404)) return StorageOperationStatus.TransientFailure;

        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var code = doc.RootElement.TryGetProperty("error", out var err) ? err.GetString() : null;
            if (code is "NoSuchKey" or "EntityNotFound") return StorageOperationStatus.NotFound;
            if (status == 404 && code is null or "not_found") return StorageOperationStatus.NotFound;
            return method == HttpMethod.Post ? StorageOperationStatus.InvalidInput : StorageOperationStatus.TransientFailure;
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return status == 404 ? StorageOperationStatus.NotFound : StorageOperationStatus.TransientFailure;
        }
    }
}
