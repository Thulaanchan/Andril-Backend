using System.Net;
using System.Text.Json;
using Andril.API.Integrations.Storage;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Xml.Linq;
using Xunit;

namespace Andril.SecurityTests.Authentication;

public sealed class WorkstreamCPrivateMediaSecurityTests
{
    [Fact]
    public void StorageReadinessInspector_FailsClosedByDefault_AndDetectsLimitsAndConfiguredBuckets()
    {
        var emptyConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var defaultReport = StorageReadinessInspector.Inspect(emptyConfig);
        Assert.Equal(4, defaultReport.Buckets.Count);
        Assert.All(defaultReport.Buckets, b => Assert.Equal("disabled_fail_closed", b.ReadinessState));

        var badLimitsConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ProfilePhotos:Enabled"] = "true",
                ["ProfilePhotos:JpegQuality"] = "99",
                ["ProfilePhotos:Storage:ProjectUrl"] = "https://proj-test-123.supabase.co",
                ["ProfilePhotos:Storage:SecretKey"] = "sb_secret_test_123456"
            })
            .Build();
        var badLimitsReport = StorageReadinessInspector.Inspect(badLimitsConfig);
        Assert.False(badLimitsReport.AllEnabledReady);
        Assert.Equal("invalid_limits", badLimitsReport.Buckets.Single(b => b.BucketName == "andril-profile-photos").ReadinessState);

        var readyConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ProfilePhotos:Enabled"] = "true",
                ["ProfilePhotos:Storage:BucketName"] = "andril-profile-photos",
                ["ProfilePhotos:Storage:ProjectUrl"] = "https://proj-test-123.supabase.co",
                ["ProfilePhotos:Storage:SecretKey"] = "sb_secret_test_123456",
                ["AdditionalProfilePhotos:Enabled"] = "true",
                ["AdditionalProfilePhotos:Storage:BucketName"] = "andril-profile-additional-photos",
                ["AdditionalProfilePhotos:Storage:ProjectUrl"] = "https://proj-test-123.supabase.co",
                ["AdditionalProfilePhotos:Storage:SecretKey"] = "sb_secret_test_123456"
            })
            .Build();
        var readyReport = StorageReadinessInspector.Inspect(readyConfig);
        Assert.True(readyReport.AllEnabledReady);
        Assert.Equal("ready", readyReport.Buckets.Single(b => b.BucketName == "andril-profile-photos").ReadinessState);
        Assert.Equal("ready", readyReport.Buckets.Single(b => b.BucketName == "andril-profile-additional-photos").ReadinessState);
    }

    [Fact]
    public async Task ReadinessEndpoint_ReportsStorageStatusWithoutLeakingBucketSecrets()
    {
        const string sentinelSecret = "sb_secret_DO_NOT_LEAK_TOKEN";
        using var auth = new AuthenticationFactory();
        using var factory = auth.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            [
                new("ConnectionStrings:AndrilAccounts", ""),
                new("SupabaseAuth:ProjectUrl", ""),
                new("SupabaseAuth:SigningAlgorithm", ""),
                new("AdditionalProfilePhotos:Enabled", "true"),
                new("AdditionalProfilePhotos:Storage:BucketName", "andril-profile-additional-photos"),
                new("AdditionalProfilePhotos:Storage:ProjectUrl", "https://proj-test-123.supabase.co"),
                new("AdditionalProfilePhotos:Storage:SecretKey", sentinelSecret)
            ]));
            builder.ConfigureTestServices(services => services.PostConfigure<KeyManagementOptions>(
                options => options.XmlRepository = new EphemeralXmlRepository()));
        });

        using var client = factory.CreateClient();
        using var readiness = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, readiness.StatusCode);

        var raw = await readiness.Content.ReadAsStringAsync();
        Assert.DoesNotContain(sentinelSecret, raw);
        using var doc = JsonDocument.Parse(raw);
        var storage = doc.RootElement.GetProperty("checks").GetProperty("storage");
        Assert.Equal("ready_or_fail_closed", storage.GetProperty("status").GetString());
        Assert.Equal("fail_closed_unconfigured", storage.GetProperty("mapCaptureAttestation").GetString());
    }

    [Fact]
    public async Task SupabasePrivateStorageClient_RejectsUntrustedOriginsAndMalformedSecrets()
    {
        var handler = new CountingHttpMessageHandler();
        var client = new SupabasePrivateStorageClient(new HttpClient(handler));

        var ssrfOrigin = new Uri("https://evil.example.com");
        var upload = await client.UploadAsync(
            ssrfOrigin,
            "sb_secret_valid_token_001",
            "andril-profile-additional-photos",
            "learning/profile/slot-1/a.jpg",
            new byte[] { 0xFF, 0xD8, 0xFF },
            "image/jpeg",
            CancellationToken.None);
        Assert.Equal(StorageOperationStatus.InvalidInput, upload.Status);

        var trustedOrigin = new Uri("https://proj-test-123.supabase.co");
        var badKeyRead = await client.ReadAsync(
            trustedOrigin,
            "not-a-sb-secret-key",
            "andril-profile-additional-photos",
            "learning/profile/slot-1/a.jpg",
            1024,
            "image/jpeg",
            CancellationToken.None);
        Assert.Equal(StorageOperationStatus.InvalidInput, badKeyRead.Status);

        var badKeySign = await client.CreateSignedDownloadUrlAsync(
            trustedOrigin,
            "bad-key",
            "hobbies-gallery-private",
            "gallery/1/a.jpg",
            60,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.Equal(StorageOperationStatus.InvalidInput, badKeySign.Status);
        Assert.Equal(0, handler.CallCount);
    }

    private sealed class CountingHttpMessageHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }

    private sealed class EphemeralXmlRepository : IXmlRepository
    {
        public IReadOnlyCollection<XElement> GetAllElements() => [];
        public void StoreElement(XElement element, string friendlyName) { }
    }
}
