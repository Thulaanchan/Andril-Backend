using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Andril.API.Authentication;
using Andril.API.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Andril.SecurityTests.Authentication;

// Isolated candidate host. No production Program, provider, JWT, or database.
public sealed class TrustedSessionCommandTests
{
    [Theory]
    [InlineData(false,"",false,401)]
    [InlineData(true,"?subject=foreign",false,400)]
    [InlineData(true,"",true,400)]
    [InlineData(true,"",false,200)]
    public async Task CommandRequiresAuthenticationAndRejectsClientAuthorityFields(bool authenticated,string query,bool body,int status)
    {
        var source = new Source(); var store = new Store();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName="Development" });
        builder.Logging.ClearProviders(); builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["AccountSessions:TrustedRegistration:Enabled"]="true", ["AccountSessions:Enabled"]="true",
            ["ConnectionStrings:FinancialSessionRevisionReader"]="Host=localhost;Database=test;Username=reader",
            ["ConnectionStrings:FinancialSessionAuthorityWriter"]="Host=localhost;Database=test;Username=writer"
        });
        builder.Services.AddAuthentication("Fixture").AddScheme<AuthenticationSchemeOptions, Authentication>("Fixture",_=>{});
        builder.Services.AddAuthorization(); builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddTrustedProviderSessionSynchronization(builder.Configuration);
        builder.Services.Replace(ServiceDescriptor.Singleton<ITrustedProviderSessionSource>(source));
        builder.Services.Replace(ServiceDescriptor.Singleton<ITrustedProviderSessionStore>(store));
        await using var app=builder.Build();
        app.UseAuthentication(); app.UseAuthorization(); app.MapTrustedProviderSessionSynchronization();
        await app.StartAsync(); using var client=app.GetTestClient();
        if(authenticated) client.DefaultRequestHeaders.Add("X-Isolated-Fixture","yes");
        using var content=body ? new StringContent("{\"account\":\"foreign\"}") : null;
        using var response=await client.PostAsync("/api/v1/account/sessions/synchronize"+query,content);
        Assert.Equal((HttpStatusCode)status,response.StatusCode);
        Assert.Equal(status==200 ? 1 : 0,store.Calls);
        if(status==200) Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private sealed class Authentication(IOptionsMonitor<AuthenticationSchemeOptions> options,ILoggerFactory logger,UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options,logger,encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
            Request.Headers["X-Isolated-Fixture"]=="yes"
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("sub",Guid.NewGuid().ToString())],Scheme.Name)),Scheme.Name))
                : AuthenticateResult.NoResult());
    }
    private sealed class Source : ITrustedProviderSessionSource
    {
        private readonly VerifiedProviderSession value=new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),DateTimeOffset.UtcNow.AddMinutes(5),"fixture-only");
        public Task<VerifiedProviderSession?> ReadAsync(CancellationToken ct)=>Task.FromResult<VerifiedProviderSession?>(value);
    }
    private sealed class Store : ITrustedProviderSessionStore
    {
        internal int Calls; private LocalProviderSession? local;
        public Task<LocalProviderSession?> ReadAsync(VerifiedProviderSession source,CancellationToken ct)=>Task.FromResult(local);
        public async Task<long> ApplyAsync(ProviderSessionWrite write,Func<CancellationToken,Task<bool>> recheck,CancellationToken ct)
        {
            Calls++; Assert.True(await recheck(ct)); local=new(1,write.ExpiresAt,false); return 1;
        }
    }
}
