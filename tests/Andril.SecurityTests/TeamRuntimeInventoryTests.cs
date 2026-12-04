using System.Net;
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
        var teamSettings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(root, "src", "Andril.API", "appsettings.TeamIntegration.json"))
            .Build().AsEnumerable().Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        // Non-routable fixture database (no network or secret dependency).
        // Use the same loopback database for accounts/economy to exercise the
        // actual standalone-wallet/full-economy route collision.
        const string connection = "Host=127.0.0.1;Port=65534;Database=andril_route_fixture;Username=fixture_user;Timeout=1";
        teamSettings["ConnectionStrings:AndrilAccounts"] = connection;
        teamSettings["ConnectionStrings:AndrilEconomy"] = connection;
        teamSettings["ConnectionStrings:DefaultConnection"] = connection;
        teamSettings["ControlledQa:CombinedHost"] = "false";
        teamSettings["FinancialAuthority:ControlledQaWalletRead"] = "false";
        teamSettings["SupabaseAuth:ProjectUrl"] = "https://route-fixture.supabase.co";
        teamSettings["SupabaseAuth:SigningAlgorithm"] = "ES256";
        teamSettings["SupabaseAuth:Audience"] = "authenticated";

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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

        using var inventory = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(root, "contracts", "openapi", "api-inventory.v1.json")));
        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in new[] { "applicationHttpApis", "administrativeApis", "providerWebhooks", "healthReadinessApis" })
            foreach (var entry in inventory.RootElement.GetProperty(group).EnumerateArray())
                expected.Add(Key(entry.GetProperty("method").GetString()!, entry.GetProperty("route").GetString()!));
        Assert.Equal(212, expected.Count);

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
