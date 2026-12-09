using Andril.API.Authentication;
using Andril.Common.Accounts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Andril.SecurityTests.Common;

public sealed class AccountsRuntimeGrantConfigurationTests
{
    private const string Runtime = "Host=pooler.example.test;Port=5432;Database=postgres;Username=andril_accounts_runtime.project;SSL Mode=VerifyFull;Root Certificate=C:\\approved-ca.crt";
    private const string Issuer = "Host=pooler.example.test;Port=5432;Database=postgres;Username=andril_accounts_grant_issuer.project;SSL Mode=VerifyFull;Root Certificate=C:\\approved-ca.crt";

    [Theory]
    [InlineData(null)]
    [InlineData("Host=pooler.example.test;Port=5432;Database=postgres;Username=andril_accounts_runtime.project;SSL Mode=VerifyFull;Root Certificate=C:\\approved-ca.crt")]
    [InlineData("Host=other.example.test;Port=5432;Database=postgres;Username=andril_accounts_grant_issuer.project;SSL Mode=VerifyFull;Root Certificate=C:\\approved-ca.crt")]
    [InlineData("Host=pooler.example.test;Port=5432;Database=postgres;Username=andril_accounts_grant_issuer.other;SSL Mode=VerifyFull;Root Certificate=C:\\approved-ca.crt")]
    [InlineData("Host=pooler.example.test;Port=5432;Database=postgres;Username=andril_accounts_grant_issuer.project;SSL Mode=Disable")]
    public void MissingOrMismatchedIssuerFailsClosed(string? issuer)
    {
        var configuration = Build(Runtime, issuer);
        Assert.Throws<AccountStoreUnavailableException>(() =>
            new AccountsRuntimeGrantInterceptor(new HttpContextAccessor(), configuration));
    }

    [Fact]
    public void MatchingRestrictedEndpointsAreAcceptedOffline()
    {
        var configuration = Build(Runtime, Issuer);
        _ = new AccountsRuntimeGrantInterceptor(new HttpContextAccessor(), configuration);
    }

    private static IConfiguration Build(string runtime, string? issuer) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AndrilAccounts"] = runtime,
            ["ConnectionStrings:AndrilAccountsGrantIssuer"] = issuer
        }).Build();
}
