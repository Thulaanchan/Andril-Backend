using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Andril.API.Extensions;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.SecurityTests.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Andril.SecurityTests;

public sealed class WorkstreamFOpenApiAndReadinessTests
{
    [Fact]
    public async Task NotificationsOpenApiDescription_IsFailClosedByDefault_AndReflectsActivePersistence_AndReadinessExposesNoSecrets()
    {
        using var auth = new AuthenticationFactory();
        using var host = auth.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        var server = host.Server;

        // Default host: NotificationsController OpenAPI operation keeps fail-closed description.
        var openApiContext = await server.SendAsync(http =>
        {
            http.Request.Method = "GET";
            http.Request.Path = "/openapi/v1.json";
            http.Request.Scheme = "https";
            http.Request.Host = new("localhost");
            http.Connection.LocalIpAddress = IPAddress.Loopback;
            http.Connection.RemoteIpAddress = IPAddress.Loopback;
        });
        Assert.Equal(200, openApiContext.Response.StatusCode);
        var defaultOpenApi = await new StreamReader(openApiContext.Response.Body).ReadToEndAsync();
        using (var defaultDoc = JsonDocument.Parse(defaultOpenApi))
        {
            var notifDesc = defaultDoc.RootElement.GetProperty("paths")
                .GetProperty("/api/v1/notifications/{module}")
                .GetProperty("get")
                .GetProperty("description")
                .GetString();
            Assert.Equal("Unavailable with the current fail-closed notification authorization and storage registrations.", notifDesc);
        }

        // /health/ready surfaces all hardened subsystems without exposing any secrets.
        var readyContext = await server.SendAsync(http =>
        {
            http.Request.Method = "GET";
            http.Request.Path = "/health/ready";
            http.Request.Scheme = "https";
            http.Request.Host = new("localhost");
        });
        var readyBody = await new StreamReader(readyContext.Response.Body).ReadToEndAsync();
        using (var readyDoc = JsonDocument.Parse(readyBody))
        {
            var checks = readyDoc.RootElement.GetProperty("checks");
            Assert.True(checks.TryGetProperty("accountsDatabase", out _));
            Assert.True(checks.TryGetProperty("supabaseAuth", out _));
            Assert.True(checks.TryGetProperty("payments", out _));
            Assert.True(checks.TryGetProperty("storage", out _));
            Assert.True(checks.TryGetProperty("communication", out _));
            Assert.True(checks.TryGetProperty("ai", out _));
        }

        Assert.DoesNotContain("sb_secret_", readyBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("whsec_", readyBody, StringComparison.OrdinalIgnoreCase);

        // When active non-DenyAll INotificationRepository is registered, OpenAPI reflects active PostgreSQL storage.
        using var activeHost = auth.WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.ConfigureServices(s =>
                s.Replace(ServiceDescriptor.Scoped<INotificationRepository, ActiveTestNotificationRepository>()));
        });
        var activeOpenApiContext = await activeHost.Server.SendAsync(http =>
        {
            http.Request.Method = "GET";
            http.Request.Path = "/openapi/v1.json";
            http.Request.Scheme = "https";
            http.Request.Host = new("localhost");
            http.Connection.LocalIpAddress = IPAddress.Loopback;
            http.Connection.RemoteIpAddress = IPAddress.Loopback;
        });
        Assert.Equal(200, activeOpenApiContext.Response.StatusCode);
        var activeJson = await new StreamReader(activeOpenApiContext.Response.Body).ReadToEndAsync();
        using var activeDoc = JsonDocument.Parse(activeJson);
        var activeDesc = activeDoc.RootElement.GetProperty("paths")
            .GetProperty("/api/v1/notifications/{module}")
            .GetProperty("get")
            .GetProperty("description")
            .GetString();
        Assert.Equal("Lists and updates module-scoped notifications backed by verified PostgreSQL notification storage.", activeDesc);
    }

    [Fact]
    public async Task DevelopmentContractReference_ExposesAllDocuments_WithoutChangingRuntimeRoutes()
    {
        using var auth = new AuthenticationFactory();
        using var host = auth.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        var server = host.Server;
        async Task<HttpContext> Get(string path, bool loopback = true) =>
            await server.SendAsync(http =>
            {
                http.Request.Method = "GET";
                http.Request.Path = path;
                http.Request.Scheme = "https";
                http.Request.Host = new("localhost");
                http.Connection.LocalIpAddress = IPAddress.Loopback;
                http.Connection.RemoteIpAddress = loopback ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
            });

        foreach (var file in new[] { "andril-api.v1.yaml", "shared-groups.v1.yaml",
            "social-matching.v1.yaml", "social-questionnaire.v1.yaml",
            "social-received-likes.v1.yaml", "learning-catalogue.v1.json",
            "api-inventory.v1.json" })
        {
            var response = await Get("/openapi/contracts/" + file);
            Assert.Equal(200, response.Response.StatusCode);
            var content = await new StreamReader(response.Response.Body).ReadToEndAsync();
            Assert.Equal(File.ReadAllText(Path.Combine(GetRepositoryRoot(), "contracts", "openapi", file)), content);
        }

        // Unmapped local URLs remain subject to the existing authenticated fallback policy.
        Assert.Equal(401, (await Get("/openapi/contracts/unknown.json")).Response.StatusCode);
        Assert.Equal(404, (await Get("/openapi/contracts/api-inventory.v1.json", false)).Response.StatusCode);
        var runtime = await Get("/openapi/v1.json");
        using var doc = JsonDocument.Parse(await new StreamReader(runtime.Response.Body).ReadToEndAsync());
        var paths = doc.RootElement.GetProperty("paths");
        Assert.DoesNotContain(paths.EnumerateObject(), path => path.Name.StartsWith("/openapi/contracts/", StringComparison.Ordinal));
        Assert.False(paths.TryGetProperty("/api/v1/social/relationships/sent-likes", out _));
        Assert.Equal(200, (await Get("/swagger/index.html")).Response.StatusCode);
        Assert.Equal(200, (await Get("/swagger/runtime/index.html")).Response.StatusCode);
    }

    [Fact]
    public void AllSixOpenApiContracts_ParseCleanly_PreservePinnedOperationCounts_AndHideSensitiveInternalFields()
    {
        var root = GetRepositoryRoot();
        var openApiDir = Path.Combine(root, "contracts", "openapi");

        var expectedYamlCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["andril-api.v1.yaml"] = 180,
            ["social-questionnaire.v1.yaml"] = 3,
            ["social-matching.v1.yaml"] = 19,
            ["shared-groups.v1.yaml"] = 15,
            ["social-received-likes.v1.yaml"] = 2
        };

        var totalOps = 0;
        foreach (var (file, expectedCount) in expectedYamlCounts)
        {
            var fullPath = Path.Combine(openApiDir, file);
            Assert.True(File.Exists(fullPath), $"Missing OpenAPI contract: {fullPath}");
            var text = File.ReadAllText(fullPath);
            Assert.DoesNotContain("sb_secret_", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("whsec_", text, StringComparison.OrdinalIgnoreCase);

            var count = CountYamlOperations(text);
            Assert.Equal(expectedCount, count);
            totalOps += count;
        }

        var cataloguePath = Path.Combine(openApiDir, "learning-catalogue.v1.json");
        Assert.True(File.Exists(cataloguePath), "Missing learning-catalogue.v1.json");
        using var catalogueDoc = JsonDocument.Parse(File.ReadAllText(cataloguePath));
        var jsonOps = 0;
        foreach (var path in catalogueDoc.RootElement.GetProperty("paths").EnumerateObject())
        {
            foreach (var op in path.Value.EnumerateObject())
            {
                if (op.Name is "get" or "post" or "put" or "patch" or "delete")
                {
                    jsonOps++;
                }
            }
        }

        Assert.Equal(6, jsonOps);
        totalOps += jsonOps;
        Assert.Equal(225, totalOps);
    }

    private static int CountYamlOperations(string yaml)
    {
        var inPaths = false;
        string? currentPath = null;
        var count = 0;
        foreach (var line in yaml.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            if (line == "paths:")
            {
                inPaths = true;
                continue;
            }

            if (!inPaths) continue;
            if (line.Length > 0 && line[0] != ' ') break;

            if (Regex.IsMatch(line, @"^  (/[^:]+):$"))
            {
                currentPath = line.Trim();
                continue;
            }

            if (currentPath is not null && Regex.IsMatch(line, @"^    (get|post|put|patch|delete):$"))
            {
                count++;
            }
        }

        return count;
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

    private sealed class ActiveTestNotificationRepository : INotificationRepository
    {
        public Task AddAsync(NotificationEntry notification, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<NotificationEntry?> FindAsync(NotificationModuleScope authorizedScope, Guid notificationId, CancellationToken cancellationToken = default)
            => Task.FromResult<NotificationEntry?>(null);

        public Task<IReadOnlyList<NotificationEntry>> ListLatestAsync(NotificationModuleScope recipientScope, int maxItems, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<NotificationEntry>>(Array.Empty<NotificationEntry>());

        public Task<bool> TryMarkReadAsync(NotificationModuleScope authorizedScope, Guid notificationId, DateTimeOffset readAtUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }
}
