using Andril.API.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Communication.Chat;

public sealed class MessagingGrantConfigurationTests
{
    [Fact]
    public void EnabledChatAcceptsMatchingProjectQualifiedSessionPoolerRoles()
    {
        const string endpoint = "Host=pooler.example.invalid;Port=5432;Database=postgres;SSL Mode=VerifyFull;Root Certificate=C:\\trusted-ca.crt;Password=fixture;";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Communication:Chat:Enabled"] = "true",
            ["ConnectionStrings:AndrilAccounts"] = endpoint + "Username=andril_accounts_runtime.projectref",
            ["ConnectionStrings:AndrilMessagingRuntime"] = endpoint + "Username=andril_chat_runtime.projectref",
            ["ConnectionStrings:AndrilMessagingGrantIssuer"] = endpoint + "Username=andril_chat_grant_issuer.projectref"
        }).Build();

        new ServiceCollection().AddVerifiedCommunicationChatRuntime(config);
    }

    [Fact]
    public void EnabledChatRejectsMismatchedSessionPoolerProject()
    {
        const string endpoint = "Host=pooler.example.invalid;Port=5432;Database=postgres;SSL Mode=VerifyFull;Root Certificate=C:\\trusted-ca.crt;Password=fixture;";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Communication:Chat:Enabled"] = "true",
            ["ConnectionStrings:AndrilAccounts"] = endpoint + "Username=andril_accounts_runtime.projectref",
            ["ConnectionStrings:AndrilMessagingRuntime"] = endpoint + "Username=andril_chat_runtime.otherproject",
            ["ConnectionStrings:AndrilMessagingGrantIssuer"] = endpoint + "Username=andril_chat_grant_issuer.projectref"
        }).Build();

        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedCommunicationChatRuntime(config));
    }

    [Fact]
    public void EnabledChatRejectsMismatchedSessionPoolerCa()
    {
        const string endpoint = "Host=pooler.example.invalid;Port=5432;Database=postgres;SSL Mode=VerifyFull;Password=fixture;";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Communication:Chat:Enabled"] = "true",
            ["ConnectionStrings:AndrilAccounts"] = endpoint + "Root Certificate=C:\\trusted-ca.crt;Username=andril_accounts_runtime.projectref",
            ["ConnectionStrings:AndrilMessagingRuntime"] = endpoint + "Root Certificate=C:\\other-ca.crt;Username=andril_chat_runtime.projectref",
            ["ConnectionStrings:AndrilMessagingGrantIssuer"] = endpoint + "Root Certificate=C:\\trusted-ca.crt;Username=andril_chat_grant_issuer.projectref"
        }).Build();

        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedCommunicationChatRuntime(config));
    }

    [Theory]
    [InlineData(null, "Host=127.0.0.1;Database=fixture;Username=andril_chat_grant_issuer;Password=fixture")]
    [InlineData("Host=127.0.0.1;Database=fixture;Username=andril_chat_runtime;Password=fixture", null)]
    [InlineData("Host=127.0.0.1;Database=fixture;Username=accounts_runtime;Password=fixture", "Host=127.0.0.1;Database=fixture;Username=andril_chat_grant_issuer;Password=fixture")]
    [InlineData("Host=127.0.0.1;Database=other;Username=andril_chat_runtime;Password=fixture", "Host=127.0.0.1;Database=fixture;Username=andril_chat_grant_issuer;Password=fixture")]
    [InlineData("Host=remote.example.invalid;Database=fixture;Username=andril_chat_runtime;Password=fixture;SSL Mode=Disable", "Host=127.0.0.1;Database=fixture;Username=andril_chat_grant_issuer;Password=fixture")]
    public void EnabledChatRejectsMissingOrInvalidDedicatedConnections(string? runtime, string? issuer)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Communication:Chat:Enabled"] = "true",
            ["ConnectionStrings:AndrilAccounts"] = "Host=127.0.0.1;Database=fixture;Username=accounts_runtime;Password=fixture",
            ["ConnectionStrings:AndrilMessagingRuntime"] = runtime,
            ["ConnectionStrings:AndrilMessagingGrantIssuer"] = issuer
        }).Build();

        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedCommunicationChatRuntime(config));
    }
}
