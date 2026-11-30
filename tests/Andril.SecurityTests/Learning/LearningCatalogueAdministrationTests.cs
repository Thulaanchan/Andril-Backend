using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.API.Extensions;
using Andril.Common.Accounts.Onboarding;
using Andril.Learning.Interfaces;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Andril.SecurityTests.Learning;

public sealed class LearningCatalogueAdministrationTests
{
    private static readonly Guid Subject=Guid.Parse("328362a4-fc88-416b-90d2-89f4593df024");
    private sealed class Current:ICurrentUser,IOnboardingIdentity
    {
        public bool IsAuthenticated{get;set;}=true;public Guid? UserId{get;set;}=Subject;
        public bool Confirmed{get;set;}=true;public bool IsConfirmedFor(Guid subject)=>Confirmed&&subject==UserId;
    }
    private sealed class Grants:IAdminPermissionReader
    {
        internal bool Allowed=true;internal int Calls;internal Action<int>? Checkpoint;
        public Task<bool> HasPermissionAsync(string subject,string permission,string? moduleScope,CancellationToken cancellationToken=default)
        {Calls++;Checkpoint?.Invoke(Calls);return Task.FromResult(Allowed&&subject==Subject.ToString("D")&&permission=="synthetic.catalogue.publish"&&moduleScope=="learning");}
    }
    private sealed class Authority:ILearningCatalogueCurationAuthority
    {
        public Task<LearningCatalogueOutcome> WithAuthorizedPublicationAsync(Guid operationId,LearningCataloguePublication publication,Func<CancellationToken,Task<LearningCatalogueOutcome>> action,CancellationToken cancellationToken=default)=>Task.FromResult(LearningCatalogueOutcome.Denied);
    }
    private sealed class Publisher:ILearningCataloguePublisher
    {
        internal int Calls;internal LearningCatalogueOutcome Result=LearningCatalogueOutcome.Available;internal bool Throw;
        internal LearningCataloguePublication? Received;internal Guid Operation;
        public Task<LearningCatalogueOutcome> PublishAsync(Guid operationId,Guid? expectedRevision,LearningCataloguePublication publication,CancellationToken cancellationToken=default)
        {Calls++;Received=publication;Operation=operationId;if(Throw)throw new InvalidOperationException("PRIVATE_DATABASE_DIAGNOSTIC");return Task.FromResult(Result);}
    }
    private sealed class Auth(IOptionsMonitor<AuthenticationSchemeOptions> options,ILoggerFactory logger,UrlEncoder encoder):AuthenticationHandler<AuthenticationSchemeOptions>(options,logger,encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()=>Task.FromResult(!Request.Headers.ContainsKey("Authorization")?AuthenticateResult.NoResult():
            AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(new[]{new Claim("sub",Subject.ToString()),new Claim("role","authenticated"),new Claim("is_anonymous","false")},Scheme.Name)),Scheme.Name)));
    }
    private static IConfiguration Configuration(bool enabled=true,bool permission=true)=>new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
        ["Learning:CatalogueAdministration:Enabled"]=enabled.ToString(),["Learning:CatalogueAdministration:Permission"]=permission?"synthetic.catalogue.publish":null}).Build();
    private sealed class Host(WebApplication app,HttpClient client,Current current,Grants grants,Publisher publisher):IAsyncDisposable
    {
        internal HttpClient Http=>client;internal Current Current=>current;internal Grants Grants=>grants;internal Publisher Publisher=>publisher;
        public async ValueTask DisposeAsync(){client.Dispose();await app.DisposeAsync();}
    }
    private static async Task<Host> Open(bool grant=true,bool confirmed=true)
    {
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Testing"});builder.WebHost.UseTestServer();
        var current=new Current{Confirmed=confirmed};var grants=new Grants{Allowed=grant};var publisher=new Publisher();
        builder.Services.AddSingleton<ICurrentUser>(current);builder.Services.AddSingleton<IOnboardingIdentity>(current);builder.Services.AddSingleton<IAdminPermissionReader>(grants);
        builder.Services.AddSingleton<ILearningCataloguePublisher>(publisher);builder.Services.AddSingleton<ILearningCatalogueCurationAuthority,Authority>();
        builder.Services.AddAuthentication("synthetic-admin").AddScheme<AuthenticationSchemeOptions,Auth>("synthetic-admin",_=>{});
        builder.Services.AddVerifiedLearningCatalogueAdministration(Configuration());
        var app=builder.Build();app.Use(async(http,next)=>{http.Response.Headers.CacheControl="no-store";await next(http);});app.UseAuthentication();app.UseAuthorization();app.MapVerifiedLearningCatalogueAdministration();app.MapOpenApi();
        await app.StartAsync();var client=app.GetTestClient();client.DefaultRequestHeaders.Authorization=new("Bearer","synthetic");return new(app,client,current,grants,publisher);
    }
    private static object Payload()=>new{revision=Guid.NewGuid(),expectedRevision=(Guid?)null,approvalReference="SYNTHETIC-REVIEW",categories=new[]{new{categoryId=Guid.Parse("1dad73f4-9653-4982-b8fb-6718d160ae51"),name="Synthetic category"}},skills=new[]{new{skillId=Guid.NewGuid(),categoryId=Guid.Parse("1dad73f4-9653-4982-b8fb-6718d160ae51"),name="Synthetic skill",approved=true,status=1}}};
    private static async Task<HttpResponseMessage> Send(Host host,object? payload=null,bool key=true)
    {using var request=new HttpRequestMessage(HttpMethod.Post,LearningCatalogueAdministrationExtensions.Route){Content=JsonContent.Create(payload??Payload())};if(key)request.Headers.Add("Idempotency-Key",Guid.NewGuid().ToString());return await host.Http.SendAsync(request);}

    [Fact]
    public void DefaultDisabledAndMissingPermissionOrAuthoritativePublisherCannotActivateCuration()
    {
        var services=new ServiceCollection();services.AddVerifiedLearningCatalogueAdministration(Configuration(false));Assert.Empty(services);
        Assert.Throws<InvalidOperationException>(()=>services.AddVerifiedLearningCatalogueAdministration(Configuration(permission:false)));Assert.Empty(services);
        Assert.Throws<InvalidOperationException>(()=>services.AddVerifiedLearningCatalogueAdministration(Configuration()));Assert.Empty(services);
    }
    [Theory]
    [InlineData(false,true)] [InlineData(true,false)]
    public async Task MissingGrantOrConfirmedIdentityDeniesWithoutPublishing(bool grant,bool confirmed)
    {await using var host=await Open(grant,confirmed);using var response=await Send(host);Assert.Equal(HttpStatusCode.Forbidden,response.StatusCode);Assert.Equal(0,host.Publisher.Calls);}
    [Fact]
    public async Task AnonymousRequestsAndMissingIntentCannotReachPublisher()
    {await using var host=await Open();host.Http.DefaultRequestHeaders.Authorization=null;using(var response=await Send(host))Assert.Equal(HttpStatusCode.Unauthorized,response.StatusCode);host.Http.DefaultRequestHeaders.Authorization=new("Bearer","synthetic");using(var response=await Send(host,key:false))Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);Assert.Equal(0,host.Publisher.Calls);}
    [Theory]
    [InlineData(LearningCatalogueOutcome.Available,204)] [InlineData(LearningCatalogueOutcome.Denied,403)]
    [InlineData(LearningCatalogueOutcome.Conflict,409)] [InlineData(LearningCatalogueOutcome.CommitUnknown,409)]
    [InlineData(LearningCatalogueOutcome.Unavailable,503)]
    public async Task ExactPublicationIsDelegatedOnceAndOutcomesNeverReplay(LearningCatalogueOutcome outcome,int status)
    {await using var host=await Open();host.Publisher.Result=outcome;using var response=await Send(host);Assert.Equal(status,(int)response.StatusCode);Assert.Equal(1,host.Publisher.Calls);Assert.NotNull(host.Publisher.Received);Assert.NotEqual(Guid.Empty,host.Publisher.Operation);Assert.Equal("SYNTHETIC-REVIEW",host.Publisher.Received.ApprovalReference);Assert.True(response.Headers.CacheControl!.NoStore);}
    [Fact]
    public async Task RevokedGrantOrIdentityAtRevalidationPreventsPublication()
    {await using var host=await Open();host.Grants.Checkpoint=n=>{if(n==2)host.Current.UserId=Guid.NewGuid();};using var response=await Send(host);Assert.Equal(HttpStatusCode.Forbidden,response.StatusCode);Assert.Equal(0,host.Publisher.Calls);}
    [Fact]
    public async Task InvalidAndUnknownClientAuthorityFieldsAreRejectedWithoutPublication()
    {await using var host=await Open();using(var r=await Send(host,new{revision=Guid.Empty,expectedRevision=(Guid?)null,approvalReference="TEST",categories=Array.Empty<object>(),skills=Array.Empty<object>()}))Assert.Equal(HttpStatusCode.BadRequest,r.StatusCode);
        using(var r=await Send(host,new{revision=Guid.NewGuid(),expectedRevision=(Guid?)null,approvalReference="TEST",categories=Array.Empty<object>(),skills=Array.Empty<object>(),admin=true}))Assert.Equal(HttpStatusCode.BadRequest,r.StatusCode);Assert.Equal(0,host.Publisher.Calls);}
    [Fact]
    public async Task PublisherFailuresNeverDisclosePrivateDiagnostics()
    {await using var host=await Open();host.Publisher.Throw=true;using var r=await Send(host);Assert.Equal(HttpStatusCode.ServiceUnavailable,r.StatusCode);Assert.DoesNotContain("PRIVATE_DATABASE_DIAGNOSTIC",await r.Content.ReadAsStringAsync());Assert.Equal(1,host.Publisher.Calls);}
    [Fact]
    public async Task OpenApiPublishesVersionedStrictContractAndRequiredIntentHeader()
    {await using var host=await Open();using var json=JsonDocument.Parse(await host.Http.GetStringAsync("/openapi/v1.json"));var post=json.RootElement.GetProperty("paths").GetProperty(LearningCatalogueAdministrationExtensions.Route).GetProperty("post");Assert.True(Assert.Single(post.GetProperty("parameters").EnumerateArray(),x=>x.GetProperty("name").GetString()=="Idempotency-Key").GetProperty("required").GetBoolean());foreach(var s in new[]{"204","400","401","403","409","503"})Assert.True(post.GetProperty("responses").TryGetProperty(s,out _));}
}
