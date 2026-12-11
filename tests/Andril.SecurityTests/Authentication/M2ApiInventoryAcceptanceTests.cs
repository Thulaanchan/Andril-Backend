using System.Net;
using System.Data.Common;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Andril.Common.Accounts.Onboarding;
using Andril.Economy.Wallet;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Andril.API.Controllers.Common;
using Andril.API.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Andril.SecurityTests.Authentication;

public sealed class M2ApiInventoryAcceptanceTests
{
    private static readonly HashSet<string> Verbs = ["get", "post", "put", "patch", "delete"];
    private static readonly HashSet<string> SessionMinimalApiRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        "GET /api/v1/account/sessions/current",
        "POST /api/v1/account/sessions/revoke",
        "POST /api/v1/account/sessions/synchronize",
    };
    private static string Canonical(string path) => Regex.Replace("/" + path.TrimStart('/'), @"\{([^}:]+):[^}]+\}", "{$1}").TrimEnd('/');
    private static bool Owned(string path) => path.StartsWith("/api/v1/account", StringComparison.Ordinal)
        || path.StartsWith("/api/v1/onboarding", StringComparison.Ordinal) || path.StartsWith("/api/v1/economy", StringComparison.Ordinal);

    [Fact]
    public void Sec01CompositionTargetsPreserveExactAssemblyAccessibilityAndBinding()
    {
        Assert.Equal("Andril.API.Extensions.AccountOwnerLifecycleApi", typeof(AccountOwnerLifecycleApi).FullName);
        Assert.Equal("Andril.API.Extensions.Phase04FinancialApi", typeof(Phase04FinancialApi).FullName);
        var targets = new[]
        {
            (typeof(AccountOwnerLifecycleApi), nameof(AccountOwnerLifecycleApi.MapAccountOwnerLifecycle)),
            (typeof(Phase04FinancialApi), nameof(Phase04FinancialApi.MapPhase04Finance))
        };
        foreach (var (type, name) in targets)
        {
            Assert.Same(typeof(AccountController).Assembly, type.Assembly);
            Assert.True(type.IsNotPublic);
            var method = Assert.Single(type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic), m => m.Name == name);
            Assert.Same(type, method.DeclaringType);
            Assert.True(method.IsAssembly);
            Assert.Equal(typeof(void), method.ReturnType);
            Assert.Equal(typeof(IEndpointRouteBuilder), Assert.Single(method.GetParameters()).ParameterType);
        }
        // The independent literal route sets, count and authorization/schema assertions
        // below remain unchanged; compile-time names do not supply their expectations.
    }

    [Fact]
    public async Task DefaultM2RuntimeAndOpenApiMatchAndDraftOperationsRemainAbsent()
    {
        using var auth = new AuthenticationFactory();
        using var host = auth.WithWebHostBuilder(b =>
        {
            b.UseEnvironment(Environments.Development);
            b.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["AccountSessions:Enabled"] = "false",
                    ["AccountSessions:TrustedRegistration:Enabled"] = "false",
                    ["Andril:TeamIntegration:Enabled"] = "false",
                }));
        });
        using var client = host.CreateClient();
        var server = host.Server;
        var context = await server.SendAsync(http =>
        {
            http.Request.Method = "GET"; http.Request.Path = "/openapi/v1.json";
            http.Request.Scheme = "https"; http.Request.Host = new("localhost");
            http.Connection.LocalIpAddress = IPAddress.Loopback; http.Connection.RemoteIpAddress = IPAddress.Loopback;
        });
        Assert.Equal(200, context.Response.StatusCode);
        using var reader = new StreamReader(context.Response.Body);
        var json = await reader.ReadToEndAsync();
        using var document = JsonDocument.Parse(json);
        var paths = document.RootElement.GetProperty("paths");
        var upload = paths.GetProperty("/api/v1/account/profiles/{module}/photos/{requestId}").GetProperty("post");
        Assert.Equal("binary", upload.GetProperty("requestBody").GetProperty("content")
            .GetProperty("application/octet-stream").GetProperty("schema").GetProperty("format").GetString());
        var content = paths.GetProperty("/api/v1/account/profiles/{module}/photos/{uploadId}/content").GetProperty("get");
        Assert.Equal("binary", content.GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("image/jpeg").GetProperty("schema").GetProperty("format").GetString());
        var described = paths.EnumerateObject().Where(p => Owned(p.Name)).SelectMany(p => p.Value.EnumerateObject()
            .Where(v => Verbs.Contains(v.Name)).Select(v => v.Name.ToUpperInvariant() + " " + Canonical(p.Name))).Order().ToArray();
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => Owned(Canonical(e.RoutePattern.RawText ?? ""))).ToArray();
        var runtime = endpoints.SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
            .Select(m => m + " " + Canonical(e.RoutePattern.RawText!))).Order().ToArray();
        Assert.NotEmpty(runtime); Assert.Equal(runtime, described); Assert.Equal(runtime.Length, runtime.Distinct().Count());
        Assert.DoesNotContain(runtime, p => p.Contains("/lifecycle") || p.Contains("/economy") || p.Contains("/privacy") || p.Contains("/additional"));
        Assert.All(endpoints, e => Assert.NotEmpty(e.Metadata.GetOrderedMetadata<IAuthorizeData>()));
        var source = typeof(AccountController).Assembly.GetTypes().Where(t => t.Namespace == "Andril.API.Controllers.Common"
            || t.Namespace == "Andril.API.Controllers.Economy").Where(t => t.Name.EndsWith("Controller") && t != typeof(NotificationsController))
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>().SelectMany(a => a.HttpMethods.Select(verb => new
                {
                    controller = t.Name, action = m.Name, method = verb,
                    path = Canonical("/" + string.Join('/', new[] { t.GetCustomAttribute<RouteAttribute>()?.Template, a.Template }.Where(x => !string.IsNullOrEmpty(x)))),
                    dormant = t.IsDefined(typeof(NonControllerAttribute)) || m.IsDefined(typeof(NonActionAttribute))
                })))).OrderBy(x => x.path).ThenBy(x => x.method).ToArray();
        var controllerRoutes = source.Where(x => !x.dormant).Select(x => x.method + " " + x.path).Order();
        var mvcRuntime = runtime.Where(route => !SessionMinimalApiRoutes.Contains(route)).Order();
        Assert.Equal(controllerRoutes, mvcRuntime);
        foreach (var sessionRoute in runtime.Where(SessionMinimalApiRoutes.Contains))
        {
            Assert.Contains(sessionRoute, described);
        }
        Save("default-runtime-openapi.json", JsonSerializer.Serialize(new { runtime, source, document = document.RootElement.Clone() }, new JsonSerializerOptions { WriteIndented = true }));
    }

    [Fact]
    public async Task ExplicitLifecycleAndFinanceContractsDescribeExactlyEighteenOptInOperations()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
        builder.Services.AddAuthorization(); builder.Services.AddM2RuntimeOpenApi();
        await using var app = builder.Build();
        app.MapAccountOwnerLifecycle(); app.MapPhase04Finance(); app.MapOpenApi();
        await app.StartAsync(); using var client = app.GetTestClient();
        var json = await client.GetStringAsync("/openapi/v1.json"); using var document = JsonDocument.Parse(json);
        var paths = document.RootElement.GetProperty("paths");
        var described = paths.EnumerateObject().SelectMany(p => p.Value.EnumerateObject().Where(v => Verbs.Contains(v.Name))
            .Select(v => v.Name.ToUpperInvariant() + " " + Canonical(p.Name))).Order().ToArray();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Where(e => Owned(Canonical(e.RoutePattern.RawText ?? ""))).ToArray();
        var runtime = endpoints.SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(m => m + " " + Canonical(e.RoutePattern.RawText!))).Order().ToArray();
        Assert.Equal(18, runtime.Length); Assert.Equal(runtime, described);
        Assert.All(endpoints, e => Assert.NotEmpty(e.Metadata.GetOrderedMetadata<IAuthorizeData>()));
        foreach (var path in paths.EnumerateObject()) foreach (var operation in path.Value.EnumerateObject().Where(v => Verbs.Contains(v.Name)))
        {
            var responses = operation.Value.GetProperty("responses");
            Assert.True(responses.GetProperty("200").GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
            foreach (var error in new[] { "400", "401", "403", "409", "503" }) Assert.True(responses.TryGetProperty(error, out _));
        }
        Assert.True(document.RootElement.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("supabaseBearer", out _));
        Assert.NotEmpty(document.RootElement.GetProperty("security").EnumerateArray());
        Save("opt-in-runtime-openapi.json", JsonSerializer.Serialize(new { runtime, document = document.RootElement.Clone() }, new JsonSerializerOptions { WriteIndented = true }));
    }

    [Theory]
    [InlineData("changed_subject", 401)]
    [InlineData("confirmation_lost", 401)]
    [InlineData("store_failure", 503)]
    public async Task FinanceAccountResolutionCannotProceedAfterAuthorityChangesOrLeakStoreErrors(string scenario, int status)
    {
        var caller = new Caller();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
        builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("fixture", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ICurrentUser>(caller); builder.Services.AddSingleton<IOnboardingIdentity>(caller);
        builder.Services.AddSingleton<IWalletAccountResolver>(new Resolver(() =>
        {
            if (scenario == "store_failure") throw new StoreFailure();
            if (scenario == "changed_subject") caller.UserId = Guid.NewGuid(); else caller.Confirmed = false;
        }));
        // Deliberately no financial store/DB registration: these requests must stop before resolving it.
        await using var app = builder.Build(); app.UseAuthentication(); app.UseAuthorization();
        app.MapPhase04Finance(); await app.StartAsync();
        using var client = app.GetTestClient(); using var response = await client.GetAsync("/api/v1/economy/wallet");
        Assert.Equal(status, (int)response.StatusCode); Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("synthetic-internal-store-detail", body); Assert.DoesNotContain(caller.UserId.ToString()!, body);
    }

    private sealed class Caller : ICurrentUser, IOnboardingIdentity
    {
        public Guid? UserId { get; set; } = Guid.NewGuid(); public bool IsAuthenticated => true;
        public bool Confirmed = true; public bool IsConfirmedFor(Guid subject) => Confirmed && UserId == subject;
    }
    private sealed class Resolver(Action action) : IWalletAccountResolver
    { public Task<Guid> ResolveAccountIdAsync(CancellationToken cancellationToken = default) { action(); return Task.FromResult(Guid.NewGuid()); } }
    private sealed class StoreFailure() : DbException("synthetic-internal-store-detail");
    private sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString())], Scheme.Name)), Scheme.Name)));
    }

    private static void Save(string name, string value)
    {
        // Optional local evidence only; normal CI does not create tracked artifacts.
        var directory = Environment.GetEnvironmentVariable("ANDRIL_M2_API_EVIDENCE");
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory); File.WriteAllText(Path.Combine(directory, name), value);
    }
}
