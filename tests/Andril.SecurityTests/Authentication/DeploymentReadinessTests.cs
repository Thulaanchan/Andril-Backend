using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using System.Xml.Linq;

namespace Andril.SecurityTests.Authentication;

public sealed class DeploymentReadinessTests
{
    [Fact]
    public async Task HealthLivenessRemains200_WhileReadinessFailsClosed503WithoutDatabaseAndAuthConfig()
    {
        using var auth = new AuthenticationFactory();
        using var factory = auth.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            [
                new("ConnectionStrings:AndrilAccounts", ""),
                new("SupabaseAuth:ProjectUrl", ""),
                new("SupabaseAuth:SigningAlgorithm", ""),
                new("AccountSessions:Enabled", "true"),
                new("Payments:Providers:Stripe:WebhookSigningSecret", "must-not-leak")
            ]));
            builder.ConfigureTestServices(services => services.PostConfigure<KeyManagementOptions>(
                options => options.XmlRepository = new EphemeralXmlRepository()));
        });

        using var client = factory.CreateClient();

        using var liveness = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, liveness.StatusCode);

        using var readiness = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, readiness.StatusCode);

        var json = await readiness.Content.ReadAsStringAsync();
        Assert.DoesNotContain("must-not-leak", json);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("unready", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal("unconfigured", doc.RootElement.GetProperty("checks").GetProperty("accountsDatabase").GetProperty("status").GetString());
        Assert.Equal("unconfigured", doc.RootElement.GetProperty("checks").GetProperty("supabaseAuth").GetProperty("status").GetString());
        Assert.Equal("unconfigured", doc.RootElement.GetProperty("checks").GetProperty("accountSessions").GetProperty("status").GetString());
        Assert.Equal("fail_closed_unconfigured", doc.RootElement.GetProperty("checks").GetProperty("payments").GetProperty("status").GetString());
    }

    private sealed class EphemeralXmlRepository : IXmlRepository
    {
        public IReadOnlyCollection<XElement> GetAllElements() => [];
        public void StoreElement(XElement element, string friendlyName) { }
    }
}
