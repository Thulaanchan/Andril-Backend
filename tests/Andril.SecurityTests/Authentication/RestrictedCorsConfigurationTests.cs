using Andril.API.Extensions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Andril.SecurityTests.Authentication;

public sealed class RestrictedCorsConfigurationTests
{
    [Theory]
    [InlineData("https://admin.example.test", false)]
    [InlineData("https://admin.example.test:8443", true)]
    [InlineData("http://localhost:4200", true)]
    public void AcceptsOnlyExplicitAuthorizedOrigins(string origin, bool development)
    {
        var config = Configure(origin);
        Assert.Equal(new[] { origin }, RestrictedCorsConfiguration.ReadAllowedOrigins(config, development));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("http://admin.example.test")]
    [InlineData("https://admin.example.test/path")]
    [InlineData("https://user:secret@admin.example.test")]
    [InlineData("https://admin.example.test?token=x")]
    [InlineData("https://admin.example.test/")]
    public void RejectsUnsafeHostedOrigins(string origin)
    {
        Assert.Throws<InvalidOperationException>(() =>
            RestrictedCorsConfiguration.ReadAllowedOrigins(Configure(origin), false));
    }

    [Fact]
    public void RejectsDevelopmentHttpOriginInProductionAndDuplicateOrigins()
    {
        Assert.Throws<InvalidOperationException>(() =>
            RestrictedCorsConfiguration.ReadAllowedOrigins(Configure("http://localhost:4200"), false));
        var duplicate = new ConfigurationBuilder().AddInMemoryCollection(
        [
            new("Cors:AllowedOrigins:0", "https://admin.example.test"),
            new("Cors:AllowedOrigins:1", "https://admin.example.test")
        ]).Build();
        Assert.Throws<InvalidOperationException>(() =>
            RestrictedCorsConfiguration.ReadAllowedOrigins(duplicate, false));
    }

    private static IConfiguration Configure(string origin) =>
        new ConfigurationBuilder().AddInMemoryCollection(
        [
            new("Cors:AllowedOrigins:0", origin)
        ]).Build();
}
