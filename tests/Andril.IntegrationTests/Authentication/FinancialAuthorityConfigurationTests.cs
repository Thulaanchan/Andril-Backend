using Andril.API.Authentication;
using Andril.API.Extensions;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.IntegrationTests.Authentication;

public sealed class FinancialAuthorityConfigurationTests
{
    [Fact]
    public async Task AuthorityDesignTimeFactoryNeverOpensConnections()
    {
        await using var context=new FinancialAuthorityDbContextFactory().CreateDbContext([]);
        Assert.Throws<InvalidOperationException>(()=>context.Database.OpenConnection());
        await Assert.ThrowsAsync<InvalidOperationException>(()=>context.Database.OpenConnectionAsync());
    }

    [Fact]
    public void AuthorityMigrationScriptCanBeGeneratedWithoutCredentialsOrConnections()
    {
        using var context=new FinancialAuthorityDbContextFactory().CreateDbContext([]);
        var script=context.GetService<IMigrator>().GenerateScript();
        Assert.Contains("andril_security_authority.sessions",script);
        Assert.Contains("apply_session_event",script);
        Assert.Contains("financial_authority_wallet_read",script);
        Assert.DoesNotContain("CREATE ROLE",script);
    }
    [Theory]
    [InlineData("missing-source",false)]
    [InlineData("invalid-projection",false)]
    [InlineData("overlong-projection",false)]
    [InlineData("wrong-issuer",false)]
    [InlineData("remote-unverified-tls",false)]
    [InlineData("remote-verified-tls",true)]
    [InlineData("local",true)]
    public void ProviderConfigurationRequiresExplicitSourcePinnedIssuerAndSafeSqlIdentifier(string scenario,bool expected)
    {
        var settings=Settings();
        if(scenario=="missing-source")settings.Remove("ConnectionStrings:FinancialSessionAuthority");
        if(scenario=="invalid-projection")settings["FinancialAuthority:ProviderSessionProjection"]="scope.fn; SELECT 1";
        if(scenario=="overlong-projection")settings["FinancialAuthority:ProviderSessionProjection"]=new string('a',64)+".reader";
        if(scenario=="wrong-issuer")settings["FinancialAuthority:ProviderIssuer"]="https://other.supabase.co/auth/v1";
        if(scenario.StartsWith("remote",StringComparison.Ordinal))settings["ConnectionStrings:FinancialSessionAuthority"]=
            "Host=provider.example.invalid;Database=fixture;Username=fixture;SSL Mode="+(scenario=="remote-verified-tls"?"VerifyFull":"Require");
        Assert.Equal(expected,PostgresProviderCurrentSessionReader.IsConfigured(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
    }

    [Theory]
    [InlineData("default",false)]
    [InlineData("missing-provider",false)]
    [InlineData("remote-wallet",false)]
    [InlineData("explicit-qa",true)]
    [InlineData("invalid-toggle",false)]
    public void LiveAuthorityRegistrationHasNoDefaultOrPermissiveFallback(string scenario,bool expected)
    {
        var settings=Settings();settings["FinancialAuthority:ControlledQaWalletRead"]=(scenario!="default").ToString();
        if(scenario=="invalid-toggle")settings["FinancialAuthority:ControlledQaWalletRead"]="not-a-boolean";
        if(scenario=="missing-provider")settings.Remove("ConnectionStrings:FinancialSessionAuthority");
        if(scenario=="remote-wallet")settings["ConnectionStrings:AndrilAccounts"]="Host=remote.example.invalid;Database=fixture;Username=fixture";
        var services=new ServiceCollection();services.AddControlledQaFinancialAuthority(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),isDevelopment:scenario=="explicit-qa");
        Assert.Equal(expected,services.Any(s=>s.ServiceType==typeof(IPhase04FinancialAuthority)));
    }

    private static Dictionary<string,string?> Settings()=>new()
    {
        ["SupabaseAuth:ProjectUrl"]="https://financial-authority-test.supabase.co",
        ["SupabaseAuth:SigningAlgorithm"]="ES256",["SupabaseAuth:Audience"]="authenticated",
        ["FinancialAuthority:ProviderIssuer"]="https://financial-authority-test.supabase.co/auth/v1",
        ["FinancialAuthority:ProviderSessionProjection"]="qa_provider.current_session",
        ["ConnectionStrings:FinancialSessionAuthority"]="Host=127.0.0.1;Database=fixture;Username=fixture",
        ["ConnectionStrings:AndrilAccounts"]="Host=127.0.0.1;Database=fixture;Username=fixture"
    };
}
