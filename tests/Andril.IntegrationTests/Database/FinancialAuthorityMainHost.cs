using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Andril.API.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Andril.IntegrationTests.Database;

// Real Program/JWT/verifier/DI/authority/persistence; controlled upstream HTTP
// and signing keys only. Not a real Supabase QA project or live-provider proof.
internal sealed class FinancialAuthorityMainHost(FinancialAuthorityDatabase database) : WebApplicationFactory<Program>
{
    private readonly ECDsa signing=ECDsa.Create(ECCurve.NamedCurves.nistP256);
    internal Func<int,CancellationToken,Task>? BeforeUserResponse;
    internal bool Unconfirmed,ForeignConfirmation;
    internal Dictionary<string,string?> Overrides { get; }=[];
    private int verifierCalls;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development"); builder.ConfigureLogging(l=>l.ClearProviders());
        var settings=new Dictionary<string,string?>
        {
            ["SupabaseAuth:ProjectUrl"]="https://financial-authority-test.supabase.co",
            ["SupabaseAuth:SigningAlgorithm"]="ES256",["SupabaseAuth:Audience"]="authenticated",
            ["SupabaseIdentity:PublishableKey"]="sb_publishable_synthetic_test_fixture",
            ["ConnectionStrings:AndrilAccounts"]=database.ReaderConnection,
            ["ConnectionStrings:AndrilEconomy"]=database.ReaderConnection,
            ["ConnectionStrings:FinancialSessionAuthority"]=database.ProviderConnection,
            ["FinancialAuthority:ControlledQaWalletRead"]="true",
            ["FinancialAuthority:ProviderIssuer"]=FinancialAuthorityDatabase.Issuer,
            ["FinancialAuthority:ProviderSessionProjection"]="qa_provider.current_session"
        };
        foreach(var setting in Overrides)settings[setting.Key]=setting.Value;
        foreach(var setting in settings) builder.UseSetting(setting.Key,setting.Value);
        builder.ConfigureAppConfiguration((_,c)=>c.AddInMemoryCollection(settings));
        builder.ConfigureTestServices(services=>
        {
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,options=>
            {
                var source=new OpenIdConnectConfiguration{Issuer=FinancialAuthorityDatabase.Issuer};
                source.SigningKeys.Add(new ECDsaSecurityKey(ECDsa.Create(signing.ExportParameters(false))){KeyId="financial-test-public"});
                options.ConfigurationManager=new StaticConfigurationManager<OpenIdConnectConfiguration>(source);
            });
            services.AddHttpClient<ISupabaseUserVerifier,SupabaseUserVerifier>()
                .ConfigurePrimaryHttpMessageHandler(()=>new Upstream(this));
            // Deliberately no replacement of the live authority, resolver,
            // provider projection reader, store, JWT handler or confirmation code.
        });
    }

    internal string Access(Guid subject,Guid session,bool expired=false,bool omitSession=false)
    {
        var claims=new List<Claim>{new("sub",subject.ToString()),new("role","authenticated"),new("is_anonymous","false",ClaimValueTypes.Boolean)};
        if(!omitSession)claims.Add(new("session_id",session.ToString()));
        var now=DateTime.UtcNow;
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(FinancialAuthorityDatabase.Issuer,"authenticated",claims,
            now.AddMinutes(-10),expired?now.AddMinutes(-1):now.AddMinutes(5),
            new SigningCredentials(new ECDsaSecurityKey(signing){KeyId="financial-test-public"},SecurityAlgorithms.EcdsaSha256)));
    }

    internal Task<HttpContext> Send(string path,string? bearer=null,CancellationToken token=default)=>Server.SendAsync(context=>
    {
        context.Request.Method="GET"; var split=path.IndexOf('?');
        context.Request.Path=split<0?path:path[..split];
        if(split>=0)context.Request.QueryString=new(path[split..]);
        context.Request.Scheme="https";context.Request.Host=new("localhost");
        context.Connection.LocalIpAddress=IPAddress.Loopback;context.Connection.RemoteIpAddress=IPAddress.Loopback;
        if(token.CanBeCanceled)context.RequestAborted=token;
        if(bearer is not null)context.Request.Headers.Authorization="Bearer "+bearer;
    },token);
    internal static async Task<string> Body(HttpContext context)
    {using var reader=new StreamReader(context.Response.Body);return await reader.ReadToEndAsync();}

    private sealed class Upstream(FinancialAuthorityMainHost fixture):HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            if(fixture.BeforeUserResponse is { } before)await before(Interlocked.Increment(ref fixture.verifierCalls),token);
            else Interlocked.Increment(ref fixture.verifierCalls);
            token.ThrowIfCancellationRequested();
            var jwt=new JwtSecurityTokenHandler().ReadJwtToken(request.Headers.Authorization!.Parameter);
            var subject=Guid.Parse(jwt.Claims.Single(c=>c.Type=="sub").Value);
            var payload=JsonSerializer.Serialize(new
            {
                id=fixture.ForeignConfirmation?Guid.NewGuid():subject,aud="authenticated",role="authenticated",is_anonymous=false,
                email="dummy@example.invalid",email_confirmed_at=fixture.Unconfirmed?(DateTimeOffset?)null:DateTimeOffset.UtcNow.AddMinutes(-1)
            });
            return new(HttpStatusCode.OK){Content=new StringContent(payload,Encoding.UTF8,"application/json")};
        }
    }
    protected override void Dispose(bool disposing){base.Dispose(disposing);if(disposing)signing.Dispose();}
}
