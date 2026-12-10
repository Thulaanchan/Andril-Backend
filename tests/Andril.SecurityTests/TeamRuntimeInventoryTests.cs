using System.Net;
using System.Security.Claims;
using Andril.API.Authorization.Admin;
using Andril.API.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Andril.SecurityTests;

/// <summary>
/// Composition-only regression for the real Program and checked-in team
/// configuration. No database connection, provider authentication, or feature
/// success is claimed. Only this isolated test host omits application hosted
/// services; normal startup still enforces all migration and role checks.
/// </summary>
public sealed class TeamRuntimeInventoryTests
{
    private static readonly string[] Verbs = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS", "TRACE"];

    [Fact]
    public async Task TeamIntegration_RegistersAndDescribesEveryCanonicalOperation_WithoutDuplicateRoutes()
    {
        var root = FindRepositoryRoot();
        using var factory = CreateTeamFactory(root);
        await AssertCanonicalInventory(factory, root);
    }

    [Fact]
    public async Task TeamIntegration_SyntheticPoliciesAreConfiguredAndServedOverHttps()
    {
        var root = FindRepositoryRoot();
        using var factory = CreateTeamFactory(root);
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        foreach (var (name, route) in new[]
        {
            ("Terms", "terms"),
            ("Privacy", "privacy"),
            ("CommunityGuidelines", "community-guidelines")
        })
        {
            Assert.StartsWith("team-integration-", configuration[$"AccountPolicies:{name}:Version"]);
            Assert.Equal("en", configuration[$"AccountPolicies:{name}:Language"]);
            Assert.Equal($"https://localhost:7443/team-integration/policies/{route}",
                configuration[$"AccountPolicies:{name}:Url"]);
            var response = await factory.Server.SendAsync(context =>
            {
                context.Request.Method = "GET";
                context.Request.Path = $"/team-integration/policies/{route}";
                context.Request.Scheme = "https";
                context.Request.Host = new("localhost", 7443);
                context.Connection.LocalIpAddress = IPAddress.Loopback;
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
            });
            Assert.Equal(200, response.Response.StatusCode);
            Assert.Contains("text/html", response.Response.ContentType, StringComparison.Ordinal);
            Assert.Contains("NOT AN APPROVED PRODUCTION POLICY",
                await new StreamReader(response.Response.Body).ReadToEndAsync(), StringComparison.Ordinal);
        }
    }

    private const string MapModerationSection = "Hobbies:Map:Moderation";
    private const string MapModerationPermission = "hobbies.map.moderation";

    [Fact]
    public void MapModeration_TeamTemplateUsesTheExplicitCanonicalPermission()
    {
        var root = FindRepositoryRoot();
        var template = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(root, "src", "Andril.API", "appsettings.TeamIntegration.json"))
            .Build();
        Assert.True(template.GetValue<bool>($"{MapModerationSection}:Enabled"));
        Assert.Equal(MapModerationPermission, template[$"{MapModerationSection}:RequiredPermission"]);
        Assert.Null(template[$"{MapModerationSection}:Permission"]);

        using var factory = CreateTeamFactory(root);
        AssertMapModerationPolicies(factory.Services.GetRequiredService<EndpointDataSource>().Endpoints,
            MapModerationPermission);
    }

    [Theory]
    [InlineData("  moderation.case.read  ", null, "moderation.case.read")]
    [InlineData(null, null, MapModerationPermission)]
    [InlineData(null, "hobbies.map.moderate", MapModerationPermission)]
    [InlineData(MapModerationPermission, "moderation.case.read", MapModerationPermission)]
    public async Task MapModeration_UsesOnlyRequiredPermissionOrTheCanonicalFallback(
        string? configuredPermission, string? legacyPermission, string expectedPermission)
    {
        await using var app = CreateMapModerationTestApp(configuredPermission, legacyPermission);
        AssertMapModerationPolicies(MapTestEndpoints(app), expectedPermission);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void MapModeration_RejectsBlankRequiredPermissionWhenEnabled(string configuredPermission)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedHobbiesMap(
                MapTestConfiguration(configuredPermission, legacyPermission: null, moderationEnabled: true)));

        Assert.Contains("non-empty RequiredPermission", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MapModeration_DisabledModerationDoesNotMapReviewerEndpoints()
    {
        await using var app = CreateMapModerationTestApp(configuredPermission: "", moderationEnabled: false);
        var endpoints = MapTestEndpoints(app);
        Assert.Contains(endpoints, endpoint =>
            endpoint.RoutePattern.RawText == "/api/v1/hobbies/map/attractions");
        Assert.Empty(MapModerationEndpoints(endpoints));
    }

    [Theory]
    [InlineData("moderation.case.read", AdminModuleScope.Hobbies, false)]
    [InlineData(MapModerationPermission, AdminModuleScope.Social, false)]
    [InlineData(null, null, false)]
    [InlineData(MapModerationPermission, AdminModuleScope.Hobbies, true)]
    public async Task MapModeration_RealEndpointPoliciesCheckExactPermissionAndModule(
        string? grantedPermission, string? grantedModule, bool expectedSuccess)
    {
        var subject = Guid.NewGuid().ToString("D");
        var grant = new MapReviewerPermissionFixture(subject, grantedPermission, grantedModule);
        await using var app = CreateMapModerationTestApp(MapModerationPermission, permissionReader: grant);
        var policies = AssertMapModerationPolicies(MapTestEndpoints(app), MapModerationPermission);
        var reviewer = new ClaimsPrincipal(new ClaimsIdentity(
            [new("sub", subject), new("role", "authenticated"), new("is_anonymous", "false")], "TestAuth"));

        using var scope = app.Services.CreateScope();
        var authorization = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        foreach (var policy in policies)
        {
            var result = await authorization.AuthorizeAsync(reviewer, resource: null, policy);
            Assert.Equal(expectedSuccess, result.Succeeded);
        }
    }

    private static IConfiguration MapTestConfiguration(
        string? configuredPermission, string? legacyPermission, bool moderationEnabled)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Hobbies:Map:Enabled"] = "true",
            ["Hobbies:Map:RuntimeRole"] = "andril_map_route_fixture",
            ["ConnectionStrings:HobbiesMap"] = "Host=127.0.0.1;Port=65534;Database=andril_route_fixture;Username=fixture_user",
            [$"{MapModerationSection}:Enabled"] = moderationEnabled ? "true" : "false"
        };
        if (configuredPermission is not null)
            settings[$"{MapModerationSection}:RequiredPermission"] = configuredPermission;
        if (legacyPermission is not null)
            settings[$"{MapModerationSection}:Permission"] = legacyPermission;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static WebApplication CreateMapModerationTestApp(
        string? configuredPermission, string? legacyPermission = null, bool moderationEnabled = true,
        IAdminPermissionReader? permissionReader = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(permissionReader ?? new DenyAllAdminPermissionReader());
        builder.Services.AddScoped<IAuthorizationHandler, AdminModulePermissionHandler>();
        builder.Services.AddVerifiedHobbiesMap(MapTestConfiguration(configuredPermission, legacyPermission, moderationEnabled));
        var app = builder.Build();
        app.MapVerifiedHobbiesMap();
        return app;
    }

    private static RouteEndpoint[] MapTestEndpoints(WebApplication app) =>
        ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToArray();

    private static RouteEndpoint[] MapModerationEndpoints(IEnumerable<Endpoint> endpoints) =>
        endpoints.OfType<RouteEndpoint>().Where(endpoint =>
            endpoint.RoutePattern.RawText?.StartsWith("/api/v1/hobbies/map/moderation/", StringComparison.Ordinal) == true)
            .ToArray();

    private static AuthorizationPolicy[] AssertMapModerationPolicies(
        IEnumerable<Endpoint> endpoints, string expectedPermission)
    {
        var moderationEndpoints = MapModerationEndpoints(endpoints);
        Assert.Equal(3, moderationEndpoints.Length);
        return moderationEndpoints.Select(endpoint =>
        {
            var policy = Assert.Single(endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>());
            var requirement = Assert.Single(policy.Requirements.OfType<AdminModulePermissionRequirement>());
            Assert.Equal(expectedPermission, requirement.Permission);
            Assert.Equal(AdminModuleScope.Hobbies, requirement.ModuleScope);
            return policy;
        }).ToArray();
    }

    private sealed class MapReviewerPermissionFixture(string subject, string? allowedPermission, string? allowedModule)
        : IAdminPermissionReader
    {
        public Task<bool> HasPermissionAsync(string verifiedSubject, string permission, string? moduleScope,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(verifiedSubject == subject && permission == allowedPermission && moduleScope == allowedModule);
    }

    private static WebApplicationFactory<Program> CreateTeamFactory(string root)
    {
        var teamSettings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(root, "src", "Andril.API", "appsettings.TeamIntegration.json"))
            .Build().AsEnumerable().Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        // Non-routable fixture database (no network or secret dependency).
        // Use the same loopback database for accounts/economy to exercise the
        // actual standalone-wallet/full-economy route collision.
        const string connection = "Host=127.0.0.1;Port=65534;Database=andril_route_fixture;Username=fixture_user;Password=fixture-unused;Timeout=1";
        teamSettings["ConnectionStrings:AndrilAccounts"] = connection;
        teamSettings["ConnectionStrings:FinancialSessionRevisionReader"] = "Host=127.0.0.1;Port=65534;Database=andril_route_fixture;Username=andril_session_revision_reader;Timeout=1";
        teamSettings["ConnectionStrings:FinancialSessionAuthorityWriter"] = "Host=127.0.0.1;Port=65534;Database=andril_route_fixture;Username=andril_session_authority_writer;Timeout=1";
        // Composition-only loopback credentials; no database connection is made.
        teamSettings["ConnectionStrings:AndrilMessagingRuntime"] = "Host=127.0.0.1;Port=65534;Database=andril_route_fixture;Username=andril_chat_runtime;Password=fixture-unused;Timeout=1";
        teamSettings["ConnectionStrings:AndrilMessagingGrantIssuer"] = "Host=127.0.0.1;Port=65534;Database=andril_route_fixture;Username=andril_chat_grant_issuer;Password=fixture-unused;Timeout=1";
        teamSettings["ConnectionStrings:AndrilEconomy"] = connection;
        teamSettings["ConnectionStrings:DefaultConnection"] = connection;
        teamSettings["ControlledQa:CombinedHost"] = "false";
        teamSettings["FinancialAuthority:ControlledQaWalletRead"] = "false";
        teamSettings["SupabaseAuth:ProjectUrl"] = "https://route-fixture.supabase.co";
        teamSettings["SupabaseAuth:SigningAlgorithm"] = "ES256";
        teamSettings["SupabaseAuth:Audience"] = "authenticated";

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            foreach (var pair in teamSettings)
                builder.UseSetting(pair.Key, pair.Value);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(teamSettings));
            builder.ConfigureTestServices(services =>
            {
                // Suppress only application-owned background/startup services in
                // this route-composition fixture. Never substitute authorization,
                // persistence, financial authority, or provider implementations.
                var hosted = services.Where(descriptor =>
                    descriptor.ServiceType == typeof(IHostedService)
                    && descriptor.ImplementationType?.Assembly.GetName().Name == "Andril.API").ToArray();
                Assert.NotEmpty(hosted);
                foreach (var descriptor in hosted) services.Remove(descriptor);
            });
        });
    }

    private static async Task AssertCanonicalInventory(WebApplicationFactory<Program> factory, string root)
    {
        using var inventory = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(root, "contracts", "openapi", "api-inventory.v1.json")));
        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in new[] { "applicationHttpApis", "administrativeApis", "providerWebhooks", "healthReadinessApis" })
            foreach (var entry in inventory.RootElement.GetProperty(group).EnumerateArray())
                expected.Add(Key(entry.GetProperty("method").GetString()!, entry.GetProperty("route").GetString()!));
        Assert.Equal(215, expected.Count);

        var response = await factory.Server.SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Path = "/openapi/v1.json";
            context.Request.Scheme = "https";
            context.Request.Host = new("localhost");
            context.Connection.LocalIpAddress = IPAddress.Loopback;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
        });
        Assert.Equal(200, response.Response.StatusCode);
        using var openApi = JsonDocument.Parse(await new StreamReader(response.Response.Body).ReadToEndAsync());
        var described = openApi.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject()
                .Where(operation => Verbs.Contains(operation.Name.ToUpperInvariant()))
                .Select(operation => Key(operation.Name, path.Name)))
            .ToHashSet(StringComparer.Ordinal);
        var missing = expected.Except(described).Order(StringComparer.Ordinal).ToArray();
        Assert.True(missing.Length == 0, "Missing runtime OpenAPI operations: " + string.Join("; ", missing));

        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(method => Key(method, endpoint.RoutePattern.RawText ?? "")))
            .ToArray();
        var counts = endpoints.GroupBy(key => key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var incorrect = expected.Where(key => counts.GetValueOrDefault(key) != 1)
            .Order(StringComparer.Ordinal).Select(key => key + " (" + counts.GetValueOrDefault(key) + ")").ToArray();
        Assert.True(incorrect.Length == 0, "Missing or duplicate runtime routes: " + string.Join("; ", incorrect));

        foreach (var entry in inventory.RootElement.GetProperty("policyBlockedOperations").EnumerateArray())
        {
            var blocked = Key(entry.GetProperty("method").GetString()!, entry.GetProperty("route").GetString()!);
            Assert.DoesNotContain(blocked, described);
            Assert.DoesNotContain(blocked, endpoints);
        }
    }

    [Fact]
    public void FunctionalRegister_CoversExactCanonicalOperationsAndRetainsEvidenceBoundaries()
    {
        var root = FindRepositoryRoot();
        using var inventory = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(root, "contracts", "openapi", "api-inventory.v1.json")));
        using var register = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(root, "docs", "qa", "team-api-functional-acceptance.v1.json")));
        var rows = register.RootElement.GetProperty("operations").EnumerateArray().ToArray();
        var expected = new[] { "applicationHttpApis", "administrativeApis", "providerWebhooks", "healthReadinessApis" }
            .SelectMany(group => inventory.RootElement.GetProperty(group).EnumerateArray())
            .Select(entry => Key(entry.GetProperty("method").GetString()!, entry.GetProperty("route").GetString()!))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(215, rows.Length);
        Assert.Equal(rows.Length, rows.Select(row => row.GetProperty("id").GetString()).Distinct().Count());
        Assert.Equal(expected, rows.Select(row => Key(row.GetProperty("method").GetString()!, row.GetProperty("route").GetString()!))
            .Order(StringComparer.Ordinal));
        Assert.All(rows, row =>
        {
            var review = row.GetProperty("evidenceReview");
            var state = review.GetProperty("state").GetString();
            Assert.Contains(state, new[] { "SCOPED_HTTP_REVIEWED", "DIRECT_HTTP_REVIEW_REQUIRED" });
            Assert.False(string.IsNullOrWhiteSpace(review.GetProperty("scope").GetString()));
            if (state == "DIRECT_HTTP_REVIEW_REQUIRED")
            {
                Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("remainingEvidence").GetString()));
                Assert.NotEmpty(review.GetProperty("testClasses").EnumerateArray());
            }
        });
        // A claimed functional pass must have an auditable execution reference,
        // rather than merely the presence of a candidate test or OpenAPI path.
        foreach (var row in rows.Where(row => row.GetProperty("functionalAcceptance").GetString() == "PASS"))
        {
            Assert.True(row.TryGetProperty("functionalEvidence", out var evidence));
            Assert.Equal(JsonValueKind.Array, evidence.ValueKind);
            Assert.NotEmpty(evidence.EnumerateArray());
        }
    }

    [Fact]
    public async Task TeamIntegration_RejectsAnonymousRequestsAtEveryBearerOperation_AndChecksPublicReads()
    {
        var root = FindRepositoryRoot();
        using var factory = CreateTeamFactory(root);
        using var register = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(root, "docs", "qa", "team-api-functional-acceptance.v1.json")));
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(method => (Key: Key(method, endpoint.RoutePattern.RawText ?? ""), Endpoint: endpoint)))
            .ToLookup(pair => pair.Key, pair => pair.Endpoint, StringComparer.Ordinal);
        var failures = new List<string>();
        var bearerCount = 0;
        var publicCount = 0;
        var webhookCount = 0;
        foreach (var row in register.RootElement.GetProperty("operations").EnumerateArray())
        {
            var method = row.GetProperty("method").GetString()!;
            var route = row.GetProperty("route").GetString()!;
            var key = Key(method, route);
            var mode = row.GetProperty("access").GetString();
            var endpoint = Assert.Single(routes[key]);
            var anonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            if (mode == "provider-signature")
            {
                webhookCount++;
                // Do not send a webhook or simulate a provider signature.
                if (!anonymous) failures.Add(key + ": expected provider-specific authentication transport");
                continue;
            }

            if (mode == "user-bearer")
            {
                bearerCount++;
                // Never dispatch a mutation through an unexpectedly anonymous route.
                if (anonymous)
                {
                    failures.Add(key + ": unexpected AllowAnonymous");
                    continue;
                }
            }
            else if (mode == "public-read")
            {
                publicCount++;
                if (method != "GET" || !anonymous)
                {
                    failures.Add(key + ": public-read contract mismatch");
                    continue;
                }
            }
            else
            {
                failures.Add(key + ": unknown access classification");
                continue;
            }

            var concrete = Regex.Replace(route, @"\{([^}]+)\}", match => match.Groups[1].Value switch
            {
                "module" => "learning",
                "kind" => "courses",
                "category" => "education",
                "date" => "2026-12-04",
                "slotIndex" => "1",
                _ => "11111111-1111-4111-8111-111111111111"
            });
            try
            {
                var response = await factory.Server.SendAsync(context =>
                {
                    context.Request.Method = method;
                    context.Request.Path = concrete;
                    context.Request.Scheme = "https";
                    context.Request.Host = new("localhost");
                    context.Connection.LocalIpAddress = IPAddress.Loopback;
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                });
                var expectedStatus = mode == "user-bearer" ? 401 : route == "/health/ready" ? 503 : 200;
                // The composite EndpointDataSource and routing matcher can
                // materialize different RouteEndpoint instances for the same
                // operation. Compare the selected route and HTTP method, not
                // reference identity. Null/fallback/other routes still fail.
                var selected = response.GetEndpoint() as RouteEndpoint;
                if (selected is null
                    || !string.Equals(key, Key(method, selected.RoutePattern.RawText ?? ""), StringComparison.Ordinal)
                    || selected.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods
                        .Contains(method, StringComparer.OrdinalIgnoreCase) != true)
                    failures.Add(key + ": selected route mismatch (" + (selected?.RoutePattern.RawText ?? "none") + ")");
                if (response.Response.StatusCode != expectedStatus)
                    failures.Add(key + ": expected HTTP " + expectedStatus + ", actual " + response.Response.StatusCode);
                if (mode == "user-bearer" && response.Response.StatusCode == 401
                    && !response.Response.Headers.WWWAuthenticate.ToString().Contains("Bearer", StringComparison.OrdinalIgnoreCase))
                    failures.Add(key + ": missing Bearer challenge");
                // No response payload is recorded: even an unexpected response
                // must not put private content or configuration into CI logs.
                await response.Response.Body.DisposeAsync();
            }
            catch (Exception error)
            {
                failures.Add(key + ": " + error.GetType().Name);
            }
        }
        Assert.Equal(210, bearerCount);
        Assert.Equal(3, publicCount);
        Assert.Equal(2, webhookCount);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void AuthenticatedE2ERunner_EnforcesSecureTokenInput_AndCanonicalAssertions()
    {
        var root = FindRepositoryRoot();
        var scriptPath = Path.Combine(root, "scripts", "development", "Invoke-AndrilAuthenticatedE2E.ps1");
        Assert.True(File.Exists(scriptPath), "Missing E2E runner script.");
        var script = File.ReadAllText(scriptPath);

        Assert.Contains("[SecureString]$OrdinaryToken", script, StringComparison.Ordinal);
        Assert.Contains("[SecureString]$ForeignToken", script, StringComparison.Ordinal);
        Assert.Contains("[SecureString]$AdminToken", script, StringComparison.Ordinal);
        Assert.Contains("[SecureString]$RevocableToken", script, StringComparison.Ordinal);
        Assert.DoesNotContain("[string]$OrdinaryToken", script, StringComparison.Ordinal);
        Assert.Contains("Read-Host", script, StringComparison.Ordinal);
        Assert.Contains("-AsSecureString", script, StringComparison.Ordinal);

        Assert.Contains("/api/v1/admin/access-control/me/permissions?permission=system.health.read", script, StringComparison.Ordinal);
        Assert.Contains("perm.allowed -ne $true", script, StringComparison.Ordinal);
        Assert.Contains("$foreignAccountId -eq $ordinaryAccountId", script, StringComparison.Ordinal);
        Assert.Contains("E2E-OWN-02", script, StringComparison.Ordinal);
        Assert.Contains("E2E-OWN-03", script, StringComparison.Ordinal);
        Assert.Contains("E2E-OWN-04", script, StringComparison.Ordinal);
        Assert.Contains("E2E-FOR-02", script, StringComparison.Ordinal);
        Assert.Contains("Path = '/api/v1/communication/chat/conversations?module=social'", script, StringComparison.Ordinal);
        Assert.Contains("Path = \"/api/v1/communication/chat/conversations/$convIdDisplay/messages?module=social\"", script, StringComparison.Ordinal);
        Assert.Contains("E2E-FOR-03", script, StringComparison.Ordinal);
        Assert.Contains("E2E-FOR-04", script, StringComparison.Ordinal);
        Assert.DoesNotContain("00000000-0000-4000-8000-00000000000", script, StringComparison.Ordinal);
        Assert.Contains("E2E-REV-00", script, StringComparison.Ordinal);
        Assert.Contains("E2E-REV-01", script, StringComparison.Ordinal);
        Assert.Contains("E2E-REV-02", script, StringComparison.Ordinal);
        Assert.Contains("/api/v1/account/sessions/current", script, StringComparison.Ordinal);
        Assert.Contains("Idempotency-Key", script, StringComparison.Ordinal);
        Assert.Contains("expectedRevision", script, StringComparison.Ordinal);
        Assert.Contains("Test-AndrilModulePrerequisites", script, StringComparison.Ordinal);
    }

    private static string Key(string method, string route)
    {
        var verb = method.ToUpperInvariant();
        var path = Regex.Replace("/" + route.TrimStart('/'), @"\{([^}:]+):[^}]+\}", "{$1}").TrimEnd('/');
        // The published photo contract combines two operations into one path
        // item, while the existing controller deliberately distinguishes the
        // client request UUID (POST) from the server upload UUID (GET).
        // Reconcile only these exact method/path aliases; never erase general
        // parameter names or count the content/current/additional routes here.
        if ((verb == "POST" && path == "/api/v1/account/profiles/{module}/photos/{requestId}")
            || (verb == "GET" && path == "/api/v1/account/profiles/{module}/photos/{uploadId}"))
            path = "/api/v1/account/profiles/{module}/photos/{photoId}";
        return verb + " " + path;
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "Andril.slnx")))
            current = current.Parent;
        return current?.FullName ?? throw new InvalidOperationException("Could not locate repository root.");
    }
}
