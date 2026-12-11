using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Andril.AI.Interfaces;
using Andril.API.Extensions;
using Andril.API.Integrations.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using Xunit.Abstractions;

namespace Andril.SecurityTests;

public sealed class WorkstreamFRuntimeContractParityTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void LiveStreamCleanupWorker_IsDisabledByDefaultAndExplicitlyOptIn(
        bool enableCleanupWorker, bool expectedRegistered)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AndrilAccounts"] = "Host=localhost;Database=andril_test;Username=andril_app.test;Password=test-only",
            ["ConnectionStrings:AndrilMessagingRuntime"] = "Host=localhost;Database=andril_test;Username=andril_chat_runtime.test;Password=test-only",
            ["ConnectionStrings:AndrilMessagingGrantIssuer"] = "Host=localhost;Database=andril_test;Username=andril_chat_grant_issuer.test;Password=test-only",
            ["Communication:LiveStreaming:Enabled"] = "true",
            ["Communication:LiveStreaming:CleanupWorker:Enabled"] = enableCleanupWorker.ToString()
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddVerifiedCommunicationChatRuntime(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Equal(expectedRegistered, provider.GetServices<IHostedService>()
            .Any(service => service.GetType().Name == "LiveStreamCleanupHostedService"));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    public void ChatAttachmentCleanupWorker_RequiresExplicitOptInAndPrivateStorage(
        bool enableCleanupWorker, bool enableAttachmentUploads, bool expectedRegistered)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AndrilAccounts"] = "Host=localhost;Database=andril_test;Username=andril_app.test;Password=test-only",
            ["ConnectionStrings:AndrilMessagingRuntime"] = "Host=localhost;Database=andril_test;Username=andril_chat_runtime.test;Password=test-only",
            ["ConnectionStrings:AndrilMessagingGrantIssuer"] = "Host=localhost;Database=andril_test;Username=andril_chat_grant_issuer.test;Password=test-only",
            ["Communication:Chat:Enabled"] = enableAttachmentUploads.ToString(),
            ["Communication:Chat:Attachments:Enabled"] = enableAttachmentUploads.ToString(),
            ["Communication:Chat:Attachments:MaximumBytes"] = "1024",
            ["Communication:Chat:Attachments:AllowedMediaTypes:0"] = "image/png",
            ["Communication:Chat:Attachments:Storage:BucketName"] = "andril-chat-attachments-private",
            ["Communication:Chat:Attachments:Storage:ProjectUrl"] = "https://andril-test.supabase.co",
            ["Communication:Chat:Attachments:Storage:SecretKey"] = "sb_secret_test_only_0123456789",
            ["Communication:Chat:Attachments:CleanupWorker:Enabled"] = enableCleanupWorker.ToString()
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddVerifiedCommunicationChatRuntime(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Equal(expectedRegistered, provider.GetServices<IHostedService>()
            .Any(service => service.GetType().Name == "ChatAttachmentCleanupHostedService"));
    }

    private const string TrustedSessionRegistration = "POST /api/v1/account/sessions/synchronize";

    private static readonly string[] PolicyBlockedLearningAiOperations =
    [
        "GET /api/v1/ai/learning/acknowledgement",
        "GET /api/v1/ai/learning/conversations",
        "GET /api/v1/ai/learning/conversations/{param}",
        "GET /api/v1/ai/learning/conversations/{param}/messages",
        "POST /api/v1/ai/learning/acknowledgement",
        "POST /api/v1/ai/learning/acknowledgement/revoke",
        "POST /api/v1/ai/learning/conversations/{param}/messages",
        "POST /api/v1/ai/learning/tools/{param}"
    ];

    private static readonly Dictionary<string, string?> FullProductionFlags = new(StringComparer.Ordinal)
    {
        ["ConnectionStrings:AndrilAccounts"] = "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_app;Password=parity-unused",
        ["ConnectionStrings:AndrilMessagingRuntime"] = "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_chat_runtime;Password=parity-unused",
        ["ConnectionStrings:AndrilMessagingGrantIssuer"] = "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_chat_grant_issuer;Password=parity-unused",
        ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_app;Password=parity-unused",
        ["ConnectionStrings:AndrilEconomy"] = "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_app;Password=parity-unused",
        ["ConnectionStrings:FinancialSessionAuthorityWriter"] = "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_app;Password=parity-unused",
        ["SupabaseAuth:Url"] = "https://parity.supabase.co",
        ["SupabaseAuth:Issuer"] = "https://parity.supabase.co/auth/v1",
        ["SupabaseAuth:Audience"] = "authenticated",
        ["SupabaseAuth:PublishableKey"] = "sb_publishable_parity_only",
        ["AccountLifecycle:Modules:Enabled"] = "true",
        ["AccountLifecycle:Owner:Enabled"] = "true",
        ["AccountPrivacy:Enabled"] = "true",
        ["AccountSessions:Enabled"] = "true",
        ["AdditionalProfilePhotos:Enabled"] = "true",
        ["Admin:Runtime:Enabled"] = "true",
        ["Admin:Runtime:RuntimeRole"] = "andril_admin_runtime",
        ["AiSafety:AdminReview:Enabled"] = "true",
        ["Communication:Calling:Enabled"] = "true",
        ["Communication:LiveStreaming:Enabled"] = "true",
        ["Communication:LiveStreaming:MaximumDurationSeconds"] = "1800",
        ["Communication:LiveStreaming:MaximumParticipants"] = "25",
        ["Communication:Chat:Enabled"] = "true",
        ["Communication:Chat:RealtimeEnabled"] = "true",
        ["Communication:Chat:Attachments:Enabled"] = "true",
        ["Economy:Billing:EnableApprovedCatalogueContracts"] = "true",
        ["Economy:Runtime:Enabled"] = "true",
        ["Hobbies:Clubs:Enabled"] = "true",
        ["Hobbies:Clubs:RuntimeRole"] = "andril_hobbies_clubs_runtime",
        ["Hobbies:Community:Enabled"] = "true",
        ["Hobbies:Community:RuntimeRole"] = "andril_hobbies_community_runtime",
        ["Hobbies:Gallery:Enabled"] = "true",
        ["Hobbies:Gallery:RuntimeRole"] = "andril_hobbies_gallery_runtime",
        ["Hobbies:Map:Enabled"] = "true",
        ["Hobbies:Map:RuntimeRole"] = "andril_hobbies_map_runtime",
        ["Hobbies:Map:EnableDiscoveryVisibility"] = "true",
        ["Hobbies:Map:FlightPoints:Enabled"] = "true",
        ["Hobbies:Map:Moderation:Enabled"] = "true",
        ["Hobbies:Map:Moderation:Permission"] = "hobbies.map.moderate",
        // Default Program.cs keeps Learning AI Runtime/History disabled until an approved Learning IAiPrivacyNoticeGate exists.
        ["Learning:AiHistory:Enabled"] = "false",
        ["Learning:AiHistory:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:AiRuntime:Enabled"] = "false",
        ["Learning:AiRuntime:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:Catalogue:Enabled"] = "true",
        ["Learning:Catalogue:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:CatalogueAdministration:Enabled"] = "true",
        ["Learning:CatalogueAdministration:EnableDbPublisher"] = "true",
        ["Learning:CatalogueAdministration:Permission"] = "learning.catalogue.publish",
        ["Learning:CircleActivities:Enabled"] = "true",
        ["Learning:CircleActivities:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:Classrooms:Enabled"] = "true",
        ["Learning:Home:Enabled"] = "true",
        ["Learning:Home:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:OwnerActivities:Enabled"] = "true",
        ["Learning:OwnerActivities:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:PeerActivities:Enabled"] = "true",
        ["Learning:PeerActivities:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:PrivateCv:Enabled"] = "true",
        ["Learning:PrivateCv:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:PrivateDiary:Enabled"] = "true",
        ["Learning:PrivateDiary:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:PrivatePortfolios:Enabled"] = "true",
        ["Learning:PrivatePortfolios:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:ProjectImports:Enabled"] = "true",
        ["Learning:ProjectImports:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:Publications:Enabled"] = "true",
        ["Learning:Publications:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:Setup:Enabled"] = "true",
        ["Learning:Setup:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:SetupRead:Enabled"] = "true",
        ["Learning:SetupRead:RuntimeRole"] = "andril_learning_runtime",
        ["Learning:XpRead:Enabled"] = "true",
        ["Learning:XpRead:RuntimeRole"] = "andril_learning_runtime",
        ["Moderation:Cases:Enabled"] = "true",
        ["Notifications:EnablePersistence"] = "true",
        ["Notifications:EnablePushDeviceTokens"] = "true",
        ["ProfilePhotos:Enabled"] = "true",
        ["SharedGroups:EnableHobbies"] = "true",
        ["SharedGroups:EnableLearning"] = "true",
        ["SharedGroups:EnablePersistence"] = "true",
        ["SharedGroups:EnableSocial"] = "true",
        ["SharedGroups:RuntimeRole"] = "andril_groups_runtime",
        ["Social:ContextualAi:Enabled"] = "true",
        ["SocialMatching:EnableAbuseReporting"] = "true",
        ["SocialMatching:EnableDistanceDiscovery"] = "true",
        ["SocialMatching:Location:CellSizeDegrees"] = "0.05",
        ["SocialMatching:Location:MaximumAge"] = "01:00:00",
        ["SocialMatching:EnableExplicitEligibilityProjection"] = "true",
        ["SocialMatching:EnableInterestSelections"] = "true",
        ["SocialMatching:EnablePersistence"] = "true",
        ["SocialMatching:EnablePersonality"] = "true",
        ["SocialMatching:EnableReceivedLikes"] = "true",
        ["SocialMatching:RuntimeRole"] = "andril_social_matching_runtime",
        ["SocialQuestionnaire:EnablePersistence"] = "true",
        ["SocialQuestionnaire:RuntimeRole"] = "andril_social_questionnaire_runtime",
        ["Economy:Providers:Stripe:WebhookSecret"] = "whsec_parity_test_secret_value_only_not_real"
    };

    [Fact]
    public async Task FullRuntimeEndpoints_MatchOpenApiContracts_WhenLearningAiGatedOff()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var host = factory.WithWebHostBuilder(b =>
        {
            b.UseEnvironment(Environments.Production);
            foreach (var kvp in FullProductionFlags)
            {
                b.UseSetting(kvp.Key, kvp.Value);
            }
            b.ConfigureServices(services =>
            {
                foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)).ToList())
                {
                    services.Remove(descriptor);
                }
            });
        });

        var runtimeOps = ExtractRuntimeHttpOperations(host.Services.GetRequiredService<EndpointDataSource>());
        var streamRoutes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/v1/communication/streams", StringComparison.Ordinal) == true)
            .Where(e => e.RoutePattern.RawText != "/api/v1/communication/streams/webhooks/livekit")
            .ToArray();
        Assert.Equal(6, streamRoutes.Length);
        Assert.All(streamRoutes, endpoint =>
        {
            Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());
            Assert.Contains(endpoint.Metadata, metadata => metadata.GetType().Name == "ConfirmedIdentityRequired");
        });
        var streamWebhook = Assert.Single(
            host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            e => e.RoutePattern.RawText == "/api/v1/communication/streams/webhooks/livekit");
        Assert.Contains(streamWebhook.Metadata, metadata => metadata is IAllowAnonymous);
        Assert.DoesNotContain(streamWebhook.Metadata, metadata => metadata.GetType().Name == "ConfirmedIdentityRequired");
        var attachmentRoutes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/v1/communication/chat/conversations/", StringComparison.Ordinal) == true
                && e.RoutePattern.RawText?.Contains("attachments", StringComparison.Ordinal) == true)
            .ToArray();
        Assert.Equal(3, attachmentRoutes.Length);
        Assert.All(attachmentRoutes, endpoint =>
        {
            Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());
            Assert.Contains(endpoint.Metadata, metadata => metadata.GetType().Name == "ConfirmedIdentityRequired");
        });
        using (var client = host.CreateClient())
        using (var denied = await client.GetAsync($"/api/v1/communication/chat/conversations/{Guid.NewGuid():D}/attachments/{Guid.NewGuid():D}?module=social"))
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, denied.StatusCode);
        var openApiOps = LoadAllOpenApiOperations();

        var missingFromOpenApi = runtimeOps.Except(openApiOps, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
        var documentedNotRegistered = openApiOps.Except(runtimeOps, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();

        output.WriteLine($"RUNTIME_HTTP_OPS={runtimeOps.Count}");
        output.WriteLine($"OPENAPI_OPS={openApiOps.Count}");
        Assert.Empty(missingFromOpenApi);
        Assert.Equal(PolicyBlockedLearningAiOperations.Append(TrustedSessionRegistration).OrderBy(x => x),
            documentedNotRegistered);
    }

    [Fact]
    public async Task LearningAiEndpoints_FailClosedWithoutApprovedGate_AndMatchOpenApiWhenEnabledWithGate()
    {
        // 1. Enabling Learning:AiRuntime or Learning:AiHistory without IAiPrivacyNoticeGate fails closed at startup.
        var emptyServices = new ServiceCollection();
        var enabledConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Learning:AiHistory:Enabled"] = "true",
            ["Learning:AiHistory:RuntimeRole"] = "andril_learning_runtime",
            ["Learning:AiRuntime:Enabled"] = "true",
            ["Learning:AiRuntime:RuntimeRole"] = "andril_learning_runtime"
        }).Build();

        Assert.Throws<InvalidOperationException>(() => emptyServices.AddVerifiedLearningAiHistory(enabledConfig));
        Assert.Throws<InvalidOperationException>(() => emptyServices.AddVerifiedLearningAiRuntime(enabledConfig));

        // 2. When IAiPrivacyNoticeGate is supplied (even fail-closed DenyAllAiPrivacyNoticeGate),
        //    all 8 Learning AI routes register cleanly, match OpenAPI, and reject unauthenticated HTTP requests (401).
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(FullProductionFlags);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Learning:AiHistory:Enabled"] = "true",
            ["Learning:AiRuntime:Enabled"] = "true"
        });
        builder.Services.AddAuthentication().AddJwtBearer();
        builder.Services.AddAuthorization();
        builder.Services.AddAccounts(builder.Configuration);
        builder.Services.AddSingleton<IAiPrivacyNoticeGate, DenyAllAiPrivacyNoticeGate>();
        builder.Services.AddVerifiedLearningAiHistory(builder.Configuration);
        builder.Services.AddVerifiedLearningAiRuntime(builder.Configuration);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedLearningAiHistory();
        app.MapVerifiedLearningAiRuntime();
        await app.StartAsync();

        var learningAiRuntimeOps = ExtractRuntimeHttpOperations(app.Services.GetRequiredService<EndpointDataSource>());
        Assert.Equal(PolicyBlockedLearningAiOperations, learningAiRuntimeOps.ToArray());

        var client = app.GetTestClient();
        foreach (var (method, path) in new (HttpMethod, string)[]
        {
            (HttpMethod.Get, "/api/v1/ai/learning/acknowledgement"),
            (HttpMethod.Post, "/api/v1/ai/learning/acknowledgement"),
            (HttpMethod.Post, "/api/v1/ai/learning/acknowledgement/revoke"),
            (HttpMethod.Post, "/api/v1/ai/learning/tools/classrooms"),
            (HttpMethod.Post, $"/api/v1/ai/learning/conversations/{Guid.NewGuid():D}/messages"),
            (HttpMethod.Get, "/api/v1/ai/learning/conversations?limit=10"),
            (HttpMethod.Get, $"/api/v1/ai/learning/conversations/{Guid.NewGuid():D}"),
            (HttpMethod.Get, $"/api/v1/ai/learning/conversations/{Guid.NewGuid():D}/messages?limit=10")
        })
        {
            using var req = new HttpRequestMessage(method, path);
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }
    }

    [Fact]
    public async Task TeamIntegrationConfig_RegistersTrustedSessionIngress_AndExposesOpenApiWithoutEnablingBlockedLearningAi()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var host = factory.WithWebHostBuilder(b =>
        {
            b.UseEnvironment(Environments.Development);
            b.UseSetting("Andril:TeamIntegration:Enabled", "true");
            b.UseSetting("AccountSessions:Enabled", "true");
            b.UseSetting("AccountSessions:TrustedRegistration:Enabled", "true");
            b.UseSetting("ConnectionStrings:AndrilAccounts", "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_app;Password=parity-unused");
            b.UseSetting("ConnectionStrings:AndrilMessagingRuntime", "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_chat_runtime;Password=parity-unused");
            b.UseSetting("ConnectionStrings:AndrilMessagingGrantIssuer", "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_chat_grant_issuer;Password=parity-unused");
            b.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_app;Password=parity-unused");
            b.UseSetting("ConnectionStrings:AndrilEconomy", "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_app;Password=parity-unused");
            b.UseSetting("ConnectionStrings:FinancialSessionAuthorityWriter", "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_app;Password=parity-unused");
            b.UseSetting("ConnectionStrings:FinancialSessionRevisionReader", "Host=127.0.0.1;Port=5432;Database=andril_parity;Username=andril_session_reader;Password=parity-unused");
            b.UseSetting("SupabaseAuth:Url", "https://parity.supabase.co");
            b.UseSetting("SupabaseAuth:Issuer", "https://parity.supabase.co/auth/v1");
            b.UseSetting("SupabaseAuth:Audience", "authenticated");
            b.UseSetting("SupabaseAuth:PublishableKey", "sb_publishable_parity_only");
            b.ConfigureServices(services =>
            {
                foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)).ToList())
                {
                    services.Remove(descriptor);
                }
            });
        });

        var runtimeOps = ExtractRuntimeHttpOperations(host.Services.GetRequiredService<EndpointDataSource>());
        foreach (var blocked in PolicyBlockedLearningAiOperations)
        {
            Assert.DoesNotContain(blocked, runtimeOps);
        }
        Assert.Contains("GET /api/v1/admin/ai-safety/flags", runtimeOps);
        Assert.Contains("GET /api/v1/hobbies/map/attractions", runtimeOps);
        Assert.Contains("GET /api/learning/home", runtimeOps);
        Assert.Contains(TrustedSessionRegistration, runtimeOps);
        Assert.True(runtimeOps.Count >= 212, $"Expected >= 212 TeamIntegration ops (including QA/OpenAPI), got {runtimeOps.Count}");

        var server = host.Server;
        var healthCtx = await server.SendAsync(http =>
        {
            http.Request.Method = "GET";
            http.Request.Path = "/health";
            http.Request.Scheme = "https";
            http.Request.Host = new("localhost");
        });
        Assert.Equal(200, healthCtx.Response.StatusCode);

        var openApiCtx = await server.SendAsync(http =>
        {
            http.Request.Method = "GET";
            http.Request.Path = "/openapi/v1.json";
            http.Request.Scheme = "https";
            http.Request.Host = new("localhost");
            http.Connection.LocalIpAddress = IPAddress.Loopback;
            http.Connection.RemoteIpAddress = IPAddress.Loopback;
        });
        Assert.Equal(200, openApiCtx.Response.StatusCode);
        var openApiJson = await new StreamReader(openApiCtx.Response.Body).ReadToEndAsync();
        using var doc = JsonDocument.Parse(openApiJson);
        Assert.True(doc.RootElement.TryGetProperty("paths", out var paths));
        Assert.True(paths.GetProperty("/api/v1/account/sessions/synchronize").TryGetProperty("post", out _));
        Assert.False(paths.TryGetProperty("/api/v1/ai/learning/conversations", out _));
    }

    private SortedSet<string> ExtractRuntimeHttpOperations(EndpointDataSource dataSource)
    {
        var runtimeOps = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var endpoint in dataSource.Endpoints.OfType<RouteEndpoint>())
        {
            var raw = "/" + (endpoint.RoutePattern.RawText ?? string.Empty).TrimStart('/');
            var normalized = NormalizeRouteTemplate(raw);
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];

            if (raw.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("/auth-test/", StringComparison.OrdinalIgnoreCase))
            {
                output.WriteLine($"NON_OPENAPI_RUNTIME: {string.Join(",", methods)} {normalized}");
                continue;
            }

            foreach (var method in methods)
            {
                runtimeOps.Add($"{method.ToUpperInvariant()} {normalized}");
            }
        }

        return runtimeOps;
    }

    private static HashSet<string> LoadAllOpenApiOperations()
    {
        var root = GetRepositoryRoot();
        var openApiDir = Path.Combine(root, "contracts", "openapi");
        var ops = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var yamlFile in new[]
        {
            "andril-api.v1.yaml",
            "social-questionnaire.v1.yaml",
            "social-matching.v1.yaml",
            "shared-groups.v1.yaml",
            "social-received-likes.v1.yaml"
        })
        {
            var yaml = File.ReadAllText(Path.Combine(openApiDir, yamlFile));
            var inPaths = false;
            string? currentPath = null;
            foreach (var line in yaml.Split(["\r\n", "\n"], StringSplitOptions.None))
            {
                if (line == "paths:")
                {
                    inPaths = true;
                    continue;
                }
                if (!inPaths) continue;
                if (line.Length > 0 && line[0] != ' ') break;

                var pathMatch = Regex.Match(line, @"^  (/[^:]+):$");
                if (pathMatch.Success)
                {
                    currentPath = pathMatch.Groups[1].Value;
                    continue;
                }

                var opMatch = Regex.Match(line, @"^    (get|post|put|patch|delete):$");
                if (currentPath is not null && opMatch.Success)
                {
                    ops.Add($"{opMatch.Groups[1].Value.ToUpperInvariant()} {NormalizeRouteTemplate(currentPath)}");
                }
            }
        }

        using var catalogueDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(openApiDir, "learning-catalogue.v1.json")));
        foreach (var path in catalogueDoc.RootElement.GetProperty("paths").EnumerateObject())
        {
            foreach (var op in path.Value.EnumerateObject())
            {
                if (op.Name is "get" or "post" or "put" or "patch" or "delete")
                {
                    ops.Add($"{op.Name.ToUpperInvariant()} {NormalizeRouteTemplate(path.Name)}");
                }
            }
        }

        return ops;
    }

    private static string NormalizeRouteTemplate(string raw)
    {
        var stripped = raw.Length > 1 ? raw.TrimEnd('/') : raw;
        var withoutConstraints = Regex.Replace(stripped, @"\{([^:}]+):[^}]+\}", "{$1}");
        return Regex.Replace(withoutConstraints, @"\{[^}]+\}", "{param}");
    }

    private static string GetRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "Andril.slnx")))
        {
            current = current.Parent;
        }
        return current?.FullName ?? throw new InvalidOperationException("Could not find repository root.");
    }
}
