using System.Data.Common;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Andril.API.Authentication;
using Andril.Persistence.Repositories.Economy;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Andril.IntegrationTests;

public sealed class MainApplicationWalletRuntimeTests
{
    private const string Wallet = "/api/v1/economy/wallet";

    [Theory]
    [InlineData(false, "local", false)]
    [InlineData(true, "missing", false)]
    [InlineData(true, "remote", false)]
    [InlineData(true, "different", false)]
    [InlineData(true, "local", true)]
    public async Task MainProgramMapsOnlyWalletWhenAnExplicitAuthorityAndLocalDatabaseAreBound(
        bool authority, string database, bool mapped)
    {
        using var app = new MainFactory(authority, database);
        using var client = app.CreateClient();
        var routes = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(m => m + " " + Regex.Replace("/" + e.RoutePattern.RawText!.TrimStart('/'), @"\{([^}:]+):[^}]+\}", "{$1}"))).ToArray();
        Assert.Equal(mapped, routes.Contains("GET " + Wallet));
        Assert.Equal(mapped ? 1 : 0, routes.Count(r => r.StartsWith("GET " + Wallet, StringComparison.Ordinal)));
        Assert.DoesNotContain(routes, r => r.Contains("/lifecycle") || r.Contains("/purchases")
            || r.Contains("/premium") || r.Contains("/gifts") || r.Contains("/transfers") || r.Contains("/wallet/transfer"));
        Assert.DoesNotContain(routes, r => r.Contains("/additional") || r.Contains("/account/privacy"));
        var response = await app.Send("/openapi/v1.json");
        Assert.Equal(200, response.Response.StatusCode);
        using var document = JsonDocument.Parse(await ReadBody(response));
        var described = document.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(p => p.Value.EnumerateObject()
                .Where(v => v.Name is "get" or "post" or "put" or "patch" or "delete")
                .Select(v => v.Name.ToUpperInvariant() + " " + p.Name)).ToArray();
        Assert.Contains("GET /health/ready", described);
        Assert.Equal(mapped ? 26 : 25, described.Length);
        Assert.Equal(mapped, described.Contains("GET " + Wallet));
        Assert.Equal(described.Length, described.Distinct().Count());
        var ownedRuntime = routes.Where(r => r.Contains("/api/v1/account") || r.Contains("/api/v1/onboarding") || r.Contains("/api/v1/economy"));
        var ownedDocument = described.Where(r => r.Contains("/api/v1/account") || r.Contains("/api/v1/onboarding") || r.Contains("/api/v1/economy"));
        Assert.Equal(ownedRuntime.Order(), ownedDocument.Order());
    }

    [Fact]
    public async Task ProductionMainProgramDoesNotActivateTheDevelopmentWalletEvenWithExplicitTestBinding()
    {
        using var app = new MainFactory(true, "local", "Production");
        using var client = app.CreateClient();
        Assert.DoesNotContain(app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            e => e.RoutePattern.RawText?.Contains("/economy/wallet", StringComparison.Ordinal) == true);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.DoesNotContain(app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            e => e.RoutePattern.RawText?.Contains("openapi", StringComparison.Ordinal) == true);
        // The existing fallback authorization policy challenges unmapped URLs.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/openapi/v1.json")).StatusCode);
    }

    [Theory]
    [InlineData("absent", 401)]
    [InlineData("expired", 401)]
    [InlineData("unconfirmed", 403)]
    [InlineData("foreign-confirmation", 401)]
    public async Task ActualMainHostRejectsUnverifiedOrForeignIdentityBeforeAnyWalletDependency(string scenario, int expected)
    {
        using var app = new MainFactory(true, "local") { Confirmation = scenario };
        using var client = app.CreateClient();
        var response = await app.Send(Wallet, scenario == "absent" ? null : app.Token(scenario == "expired"));
        Assert.Equal(expected, response.Response.StatusCode);
        Assert.Equal("no-store", response.Response.Headers.CacheControl.ToString());
        Assert.Equal(0, app.AuthorityCalls);
        var body = await ReadBody(response);
        Assert.DoesNotContain("Host=", body);
        Assert.DoesNotContain(app.ForeignSubject.ToString(), body);
    }

    [Fact]
    public async Task ExplicitWalletMetadataUsesTheExistingConfirmedUserVerifierAndPerSubjectQuota()
    {
        using var app = new MainFactory(true, "local", limit: 1);
        using var client = app.CreateClient();
        // Valid JWT and real verification code with controlled upstream HTTP
        // evidence; nonloopback access must stop before any database/authority.
        var token = app.Token();
        var first = await app.Send(Wallet, token, remote: IPAddress.Parse("192.0.2.10"));
        Assert.Equal(404, first.Response.StatusCode);
        Assert.Equal(1, app.VerifierCalls);
        var second = await app.Send(Wallet, token);
        Assert.Equal(429, second.Response.StatusCode);
        Assert.True(second.Response.Headers.ContainsKey("Retry-After"));
        Assert.Equal(1, app.VerifierCalls);
        Assert.Equal(0, app.AuthorityCalls);
    }

    // Test-only unavailable source. It NEVER authorizes an account/read/write.
    // This proves composition and fail-closed edges, not a live authority or a
    // successful real-provider wallet acceptance. Normal Program registers none.
    private sealed class UnavailableAuthority(MainFactory fixture) : IPhase04FinancialAuthority
    {
        private FinancialContractException Deny() { fixture.AuthorityCalls++; return new("financial_authority_contract"); }
        public Task<SettlementPermission> BindSettlementAsync(ModuleSettlementRequest request, DbConnection connection, DbTransaction transaction, CancellationToken token) => throw Deny();
        public Task RequireCurrentAsync(DbConnection connection, DbTransaction transaction, CancellationToken token) => throw Deny();
        public Task RequirePurchaseAsync(Guid account, bool userInitiated, DbConnection connection, DbTransaction transaction, CancellationToken token) => throw Deny();
    }

    private sealed class MainFactory(bool authority, string database, string environment = "Development", int limit = 60)
        : WebApplicationFactory<Program>
    {
        private const string Issuer = "https://wallet-runtime-test.supabase.co/auth/v1";
        private readonly ECDsa signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        internal Guid Subject { get; } = Guid.NewGuid();
        internal Guid ForeignSubject { get; } = Guid.NewGuid();
        internal string Confirmation = "confirmed";
        internal int VerifierCalls, AuthorityCalls;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SupabaseAuth:ProjectUrl"] = "https://wallet-runtime-test.supabase.co",
                ["SupabaseAuth:SigningAlgorithm"] = "ES256",
                ["SupabaseAuth:Audience"] = "authenticated",
                ["SupabaseIdentity:PublishableKey"] = "sb_publishable_synthetic_test_fixture",
                ["SupabaseIdentity:AccountRequestsPerMinute"] = limit.ToString(),
                ["ConnectionStrings:AndrilAccounts"] = database == "missing" ? "" :
                    $"Host={(database == "remote" ? "db.example.invalid" : "127.0.0.1")};Port=65534;Database=andril_wallet_unconfigured;Username=runtime_fixture;Timeout=1",
                ["ConnectionStrings:AndrilEconomy"] = database == "different" ? "Host=127.0.0.1;Port=65534;Database=another_fixture;Username=runtime_fixture;Timeout=1" : null
            }));
            builder.ConfigureTestServices(services =>
            {
                if (authority) services.AddScoped<IPhase04FinancialAuthority>(_ => new UnavailableAuthority(this));
                // Preserve the actual app's JWT and SupabaseUserVerifier code.
                // Only its signing-key source and upstream HTTP are controlled.
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    var key = new ECDsaSecurityKey(ECDsa.Create(signing.ExportParameters(false))) { KeyId = "wallet-test-public" };
                    var source = new OpenIdConnectConfiguration { Issuer = Issuer };
                    source.SigningKeys.Add(key);
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(source);
                });
                services.AddHttpClient<ISupabaseUserVerifier, SupabaseUserVerifier>()
                    .ConfigurePrimaryHttpMessageHandler(() => new VerificationEvidence(this));
            });
        }

        internal string Token(bool expired = false)
        {
            var key = new ECDsaSecurityKey(signing) { KeyId = "wallet-test-public" };
            var now = DateTime.UtcNow;
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, "authenticated",
                [new("sub", Subject.ToString()), new("role", "authenticated"), new("is_anonymous", "false", ClaimValueTypes.Boolean)],
                notBefore: now.AddMinutes(-10), expires: expired ? now.AddMinutes(-1) : now.AddMinutes(5),
                signingCredentials: new SigningCredentials(key, SecurityAlgorithms.EcdsaSha256)));
        }

        internal Task<HttpContext> Send(string path, string? token = null, IPAddress? remote = null) => Server.SendAsync(context =>
        {
            context.Request.Method = "GET"; context.Request.Path = path;
            context.Request.Scheme = "https"; context.Request.Host = new("localhost");
            context.Connection.LocalIpAddress = IPAddress.Loopback;
            context.Connection.RemoteIpAddress = remote ?? IPAddress.Loopback;
            if (token is not null) context.Request.Headers.Authorization = "Bearer " + token;
        });
        protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing) signing.Dispose(); }
    }

    private sealed class VerificationEvidence(MainFactory fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            fixture.VerifierCalls++;
            var payload = JsonSerializer.Serialize(new
            {
                id = fixture.Confirmation == "foreign-confirmation" ? fixture.ForeignSubject : fixture.Subject,
                aud = "authenticated", role = "authenticated", is_anonymous = false,
                email = "fixture@example.invalid",
                email_confirmed_at = fixture.Confirmation == "unconfirmed" ? (DateTimeOffset?)null : DateTimeOffset.UtcNow.AddMinutes(-1)
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") });
        }
    }

    private static async Task<string> ReadBody(HttpContext context)
    {
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }
}
