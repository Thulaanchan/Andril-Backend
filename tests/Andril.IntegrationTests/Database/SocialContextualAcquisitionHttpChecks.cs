using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Andril.AI.ChatBox;
using Andril.AI.Interfaces;
using Andril.API.Extensions;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Andril.IntegrationTests.Database;

// In-process HTTP acceptance of actual runtime registration, startup role checks,
// endpoints, session fence, ownership source and canonical repository. The test
// substitutes only identity/actor resolution and external provider observation;
// it does not claim production Supabase or complete host acceptance.
internal static class SocialContextualAcquisitionHttpChecks
{
    internal static async Task RunAsync(FinancialAuthorityDatabase database,
        AiAuthorizedActor actorA, AiAuthorizedActor actorB)
    {
        const string attemptFunction="andril_social_ai.operate_self_attempt_metadata(uuid,uuid,uuid,uuid,uuid,uuid,text,uuid,uuid)";
        const string mockFunction="andril_social_ai.complete_self_mock_result(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid,bytea)";
        await database.Sql(database.MigrationConnection,$"""
            GRANT EXECUTE ON FUNCTION {attemptFunction},{mockFunction} TO "{database.ReaderRole}";
            """);
        var bindings = new Bindings(database,actorA,actorB);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["Social:ContextualAi:Enabled"]="true",
            ["Social:ContextualAi:EnableSelfContextOwnership"]="true",
            ["Social:ContextualAi:EnableMockProvider"]="true",
            ["SocialMatching:EnablePersistence"]="true",
            ["SocialQuestionnaire:RuntimeRole"]=database.ReaderRole,
            ["Ai:Provider:Enabled"]="false"
        });
        builder.Services.AddSingleton(bindings);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddAuthentication("C02Fixture")
            .AddScheme<AuthenticationSchemeOptions,FixtureAuthentication>("C02Fixture",_=>{});
        builder.Services.AddAuthorization();
        builder.Services.AddDbContext<SocialDbContext>(o=>o.UseNpgsql(database.ReaderConnection));
        builder.Services.AddScoped<ICurrentUser,FixtureCaller>();
        builder.Services.AddScoped<IOnboardingIdentity,FixtureIdentity>();
        builder.Services.AddScoped<IAiActorAuthorization,FixtureActor>();
        builder.Services.AddSingleton<IProviderCurrentSessionReader,FixtureProvider>();
        builder.Services.AddVerifiedSocialContextualAiRuntime(builder.Configuration);
        await using var app=builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedSocialContextualAiRuntime();
        await app.StartAsync();
        using var client=app.GetTestClient();

        const string prefix="/api/v1/social/ai/contextual";
        var requestId=Guid.NewGuid();
        var acquire=new {requestId};
        using(var denied=await Post("/context/acquire",acquire,null))
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
        using(var bad=await Post("/context/acquire",new {requestId=Guid.Empty},"b"))
            Assert.Equal(HttpStatusCode.BadRequest,bad.StatusCode);
        using(var noSelection=await Recover("b"))
            Assert.Equal(HttpStatusCode.NotFound,noSelection.StatusCode);
        using(var unauthenticated=await Recover(null))
            Assert.Equal(HttpStatusCode.Unauthorized,unauthenticated.StatusCode);
        var first=await Read(await Post("/context/acquire",acquire,"b"),HttpStatusCode.OK);
        Assert.Equal("Offered",first.GetProperty("outcome").GetString());
        Assert.Equal("AwaitingConsent",first.GetProperty("state").GetString());
        Assert.Equal(10,first.EnumerateObject().Count());
        var conversation=first.GetProperty("conversationId").GetGuid();
        var operation=first.GetProperty("operationId").GetGuid();
        var session=first.GetProperty("sessionEpoch").GetGuid();
        var epoch=first.GetProperty("moduleEpoch").GetGuid();
        var revision=first.GetProperty("revision").GetGuid();
        var notice=first.GetProperty("noticeRevision").GetString();
        Assert.Equal(database.SessionB,session);
        Assert.NotEqual(Guid.Empty,epoch);
        Assert.NotEqual(requestId,conversation);
        Assert.NotEqual(requestId,operation);
        Assert.False(string.IsNullOrWhiteSpace(first.GetProperty("recommendationDescription").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(first.GetProperty("currentConversationUseDescription").GetString()));
        var replay=await Read(await Post("/context/acquire",acquire,"b"),HttpStatusCode.OK);
        Assert.Equal("AlreadyRecorded",replay.GetProperty("outcome").GetString());
        Assert.Equal(conversation,replay.GetProperty("conversationId").GetGuid());
        Assert.Equal(operation,replay.GetProperty("operationId").GetGuid());
        Assert.Equal(revision,replay.GetProperty("revision").GetGuid());

        var recovered=await Read(await Recover("b"),HttpStatusCode.OK);
        Assert.Equal("AwaitingConsent",recovered.GetProperty("state").GetString());
        Assert.Equal(conversation,recovered.GetProperty("conversationId").GetGuid());
        Assert.Equal(revision,recovered.GetProperty("revision").GetGuid());
        Assert.Equal(notice,recovered.GetProperty("noticeRevision").GetString());
        var decline=new {requestId=Guid.NewGuid(),conversationId=conversation,operationId=operation,
            offerRevision=revision,noticeRevision=notice,action="not_now"};
        using(var stale=await Post("/consent/decision",new {decline.requestId,decline.conversationId,
            decline.operationId,decline.offerRevision,noticeRevision="stale-notice",decline.action},"b"))
            Assert.Equal(HttpStatusCode.BadRequest,stale.StatusCode);
        using(var foreign=await Post("/consent/decision",decline,"a"))
            Assert.Contains(foreign.StatusCode,new[]{HttpStatusCode.Forbidden,HttpStatusCode.Conflict});
        var declined=await Read(await Post("/consent/decision",decline,"b"),HttpStatusCode.OK);
        Assert.Equal("DecisionRecorded",declined.GetProperty("outcome").GetString());
        Assert.Equal("Declined",declined.GetProperty("state").GetString());
        var sameDecision=await Read(await Post("/consent/decision",decline,"b"),HttpStatusCode.OK);
        Assert.Equal("AlreadyRecorded",sameDecision.GetProperty("outcome").GetString());
        Assert.Equal(declined.GetProperty("revision").GetGuid(),sameDecision.GetProperty("revision").GetGuid());
        using(var oldOffer=await Post("/context/acquire",acquire,"b"))
            Assert.Equal(HttpStatusCode.Conflict,oldOffer.StatusCode);

        var declinedRecovery=await Read(await Recover("b"),HttpStatusCode.OK);
        Assert.Equal("Declined",declinedRecovery.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null,declinedRecovery.GetProperty("noticeRevision").ValueKind);
        var continuation=new {requestId=Guid.NewGuid(),previousConversationId=conversation,previousOperationId=operation};
        // Simulate interruption after the first transaction commits the successor
        // and explicit event, before the canonical offer transaction runs.
        Guid interruptedOperation;
        await using (var interruptedDb=new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql(database.ReaderConnection).Options))
        {
            await using var interruptedTx=await interruptedDb.Database.BeginTransactionAsync();
            interruptedOperation=await interruptedDb.Database.SqlQuery<Guid>($"""
                SELECT operation_id AS "Value" FROM andril_social_ai.continue_self_context(
                    {database.SubjectB},{actorB.UserId},{actorB.ModuleProfileId},{session},{epoch},
                    {conversation},{operation},{continuation.requestId})
                """).SingleAsync();
            await interruptedTx.CommitAsync();
        }
        Assert.NotEqual(Guid.Empty,interruptedOperation);
        using(var unresolved=await Recover("b"))
            Assert.Equal(HttpStatusCode.Conflict,unresolved.StatusCode);
        using(var unauthorizedRetry=await Reconcile(null))
            Assert.Equal(HttpStatusCode.Unauthorized,unauthorizedRetry.StatusCode);
        var repaired=await Read(await Reconcile("b"),HttpStatusCode.OK);
        Assert.Equal("AwaitingConsent",repaired.GetProperty("state").GetString());
        Assert.Equal(conversation,repaired.GetProperty("conversationId").GetGuid());
        Assert.Equal(interruptedOperation,repaired.GetProperty("operationId").GetGuid());
        var repairedAgain=await Read(await Reconcile("b"),HttpStatusCode.OK);
        Assert.Equal(repaired.GetProperty("revision").GetGuid(),repairedAgain.GetProperty("revision").GetGuid());
        var next=await Read(await Post("/context/acquire",continuation,"b"),HttpStatusCode.OK);
        Assert.Equal("AlreadyRecorded",next.GetProperty("outcome").GetString());
        Assert.Equal(interruptedOperation,next.GetProperty("operationId").GetGuid());
        Assert.Equal(conversation,next.GetProperty("conversationId").GetGuid());
        var nextOperation=next.GetProperty("operationId").GetGuid();
        Assert.NotEqual(operation,nextOperation);
        var allow=new {requestId=Guid.NewGuid(),conversationId=conversation,operationId=nextOperation,
            offerRevision=next.GetProperty("revision").GetGuid(),noticeRevision=notice,action="allow"};
        var grant=await Read(await Post("/consent/decision",allow,"b"),HttpStatusCode.OK);
        Assert.Equal("GrantedUnused",grant.GetProperty("state").GetString());
        Assert.Equal("DecisionRecorded",grant.GetProperty("outcome").GetString());
        var status=new {conversationId=conversation,operationId=nextOperation,sessionEpoch=session,moduleEpoch=epoch};
        var current=await Read(await Post("/consent/status",status,"b"),HttpStatusCode.OK);
        Assert.Equal("GrantedUnused",current.GetProperty("state").GetString());
        var recoveredGrant=await Read(await Recover("b"),HttpStatusCode.OK);
        Assert.Equal("GrantedUnused",recoveredGrant.GetProperty("state").GetString());
        Assert.Equal(grant.GetProperty("revision").GetGuid(),recoveredGrant.GetProperty("revision").GetGuid());
        Assert.Equal(JsonValueKind.Null,recoveredGrant.GetProperty("noticeRevision").ValueKind);
        // A grant is not an attempt. A client cannot enter provider evaluation
        // with a fabricated attempt, including a replay of the same selector.
        var forgedAttempt=new {status.conversationId,status.operationId,status.sessionEpoch,status.moduleEpoch,
            consentRevision=grant.GetProperty("revision").GetGuid(),attemptId=Guid.NewGuid()};
        using(var anonymous=await Post("/recommendations/evaluate",forgedAttempt,null))
            Assert.Equal(HttpStatusCode.Unauthorized,anonymous.StatusCode);
        foreach(var caller in new[]{"b","b","a"})
        {
            using var evaluation=await Post("/recommendations/evaluate",forgedAttempt,caller);
            Assert.Equal(HttpStatusCode.Forbidden,evaluation.StatusCode);
            Assert.True(evaluation.Headers.CacheControl?.NoStore == true);
        }
        var afterForged=await Read(await Recover("b"),HttpStatusCode.OK);
        Assert.Equal("GrantedUnused",afterForged.GetProperty("state").GetString());
        Assert.Equal(grant.GetProperty("revision").GetGuid(),afterForged.GetProperty("revision").GetGuid());
        var mockSelector=new {conversationId=conversation,operationId=nextOperation};
        using(var anonymousMock=await Post("/mock/evaluate",mockSelector,null))
            Assert.Equal(HttpStatusCode.Unauthorized,anonymousMock.StatusCode);
        using(var foreignMock=await Post("/mock/evaluate",mockSelector,"a"))
            Assert.Equal(HttpStatusCode.Forbidden,foreignMock.StatusCode);
        var mock=await Read(await Post("/mock/evaluate",mockSelector,"b"),HttpStatusCode.OK);
        Assert.Equal("mock",mock.GetProperty("kind").GetString());
        Assert.StartsWith("[MOCK] Social AI test response.",mock.GetProperty("content").GetString());
        using(var duplicateMock=await Post("/mock/evaluate",mockSelector,"b"))
            Assert.Equal(HttpStatusCode.Conflict,duplicateMock.StatusCode);
        var withdrawalOffer=await Read(await Post("/context/acquire",new {requestId=Guid.NewGuid(),
            previousConversationId=conversation,previousOperationId=nextOperation},"b"),HttpStatusCode.OK);
        var withdrawalOperation=withdrawalOffer.GetProperty("operationId").GetGuid();
        var withdrawalGrant=await Read(await Post("/consent/decision",new {requestId=Guid.NewGuid(),
            conversationId=conversation,operationId=withdrawalOperation,
            offerRevision=withdrawalOffer.GetProperty("revision").GetGuid(),noticeRevision=notice,action="allow"},"b"),HttpStatusCode.OK);
        Assert.Equal("GrantedUnused",withdrawalGrant.GetProperty("state").GetString());
        var withdrawalStatus=new {conversationId=conversation,operationId=withdrawalOperation,
            sessionEpoch=session,moduleEpoch=epoch};
        var withdrawal=await Read(await Post("/consent/apply",new {withdrawalStatus.conversationId,withdrawalStatus.operationId,
            withdrawalStatus.sessionEpoch,withdrawalStatus.moduleEpoch,requestId=Guid.NewGuid(),action="withdraw"},"b"),HttpStatusCode.OK);
        Assert.Equal("Withdrawn",withdrawal.GetProperty("outcome").GetString());
        Assert.Equal("Revoked",withdrawal.GetProperty("state").GetString());
        var revoked=await Read(await Post("/consent/status",withdrawalStatus,"b"),HttpStatusCode.OK);
        Assert.Equal("Revoked",revoked.GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null,revoked.GetProperty("state").ValueKind);
        var recoveredRevoked=await Read(await Recover("b"),HttpStatusCode.OK);
        Assert.Equal("Revoked",recoveredRevoked.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null,recoveredRevoked.GetProperty("revision").ValueKind);
        // Logout while a new, unused grant is active, rather than only after withdrawal.
        var finalOffer=await Read(await Post("/context/acquire",new {requestId=Guid.NewGuid(),
            previousConversationId=conversation,previousOperationId=withdrawalOperation},"b"),HttpStatusCode.OK);
        var finalOperation=finalOffer.GetProperty("operationId").GetGuid();
        var finalGrant=await Read(await Post("/consent/decision",new {requestId=Guid.NewGuid(),
            conversationId=conversation,operationId=finalOperation,
            offerRevision=finalOffer.GetProperty("revision").GetGuid(),noticeRevision=notice,action="allow"},"b"),HttpStatusCode.OK);
        Assert.Equal("GrantedUnused",finalGrant.GetProperty("state").GetString());
        await database.Sql(database.AdminConnection,"""
            UPDATE qa_provider.sessions SET valid_until=clock_timestamp()-interval '1 second'
            WHERE subject_id=@p0 AND session_id=@p1
            """,database.SubjectB,database.SessionB);
        using(var expired=await Post("/mock/evaluate",
            new {conversationId=conversation,operationId=finalOperation},"b"))
            Assert.Contains(expired.StatusCode,new[]{HttpStatusCode.Forbidden,HttpStatusCode.Conflict});
        var logoutEvent=Guid.NewGuid();
        Assert.Equal(2L,await database.SessionEvent(database.B,"revoke",1,logoutEvent));
        await using (var inspection=new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql(database.MigrationConnection).Options))
        {
            Assert.Equal(6,await inspection.Database.SqlQuery<int>($"""
                SELECT state AS "Value" FROM andril_social_ai.consents WHERE operation_id={finalOperation}
                """).SingleAsync());
            Assert.Equal(1,await inspection.Database.SqlQuery<int>($"""
                SELECT count(*)::integer AS "Value" FROM andril_social_ai.consent_invalidations
                WHERE operation_id={finalOperation} AND reason=2
                """).SingleAsync());
            Assert.Equal(2L,await database.SessionEvent(database.B,"revoke",1,logoutEvent));
            Assert.Equal(1,await inspection.Database.SqlQuery<int>($"""
                SELECT count(*)::integer AS "Value" FROM andril_social_ai.consent_invalidations
                WHERE operation_id={finalOperation} AND reason=2
                """).SingleAsync());
        }
        var staleStatus=new {conversationId=conversation,operationId=finalOperation,sessionEpoch=session,moduleEpoch=epoch};
        using(var stale=await Post("/consent/status",staleStatus,"b"))
        {
            if(stale.StatusCode==HttpStatusCode.OK)
            {
                using var staleBody=JsonDocument.Parse(await stale.Content.ReadAsStringAsync());
                Assert.Equal("Denied",staleBody.RootElement.GetProperty("outcome").GetString());
                Assert.Equal(JsonValueKind.Null,staleBody.RootElement.GetProperty("state").ValueKind);
            }
            else Assert.Contains(stale.StatusCode,new[]{HttpStatusCode.Forbidden,HttpStatusCode.Conflict});
        }
        using(var staleRecovery=await Reconcile("b"))
            Assert.Contains(staleRecovery.StatusCode,new[]{HttpStatusCode.Forbidden,HttpStatusCode.NotFound});
        using(var staleEvaluation=await Post("/recommendations/evaluate",new {staleStatus.conversationId,
            staleStatus.operationId,staleStatus.sessionEpoch,staleStatus.moduleEpoch,
            consentRevision=finalGrant.GetProperty("revision").GetGuid(),attemptId=Guid.NewGuid()},"b"))
            Assert.Equal(HttpStatusCode.Forbidden,staleEvaluation.StatusCode);
        using(var loggedOut=await Post("/context/acquire",new {requestId=Guid.NewGuid()},"b"))
            Assert.Contains(loggedOut.StatusCode,new[]{HttpStatusCode.Forbidden,HttpStatusCode.Conflict});
        using(var lost=await Recover("b"))
            Assert.Contains(lost.StatusCode,new[]{HttpStatusCode.Forbidden,HttpStatusCode.NotFound});
        await app.StopAsync();
        await database.Sql(database.MigrationConnection,$"""
            REVOKE EXECUTE ON FUNCTION {attemptFunction},{mockFunction} FROM "{database.ReaderRole}";
            """);

        async Task<HttpResponseMessage> Reconcile(string? actor)
        {
            using var message=new HttpRequestMessage(HttpMethod.Post,prefix+"/context/recover");
            if(actor is not null) message.Headers.Authorization=new AuthenticationHeaderValue("Bearer","fixture-"+actor);
            return await client.SendAsync(message);
        }

        async Task<HttpResponseMessage> Recover(string? actor)
        {
            using var message=new HttpRequestMessage(HttpMethod.Get,prefix+"/context/recover");
            if(actor is not null) message.Headers.Authorization=new AuthenticationHeaderValue("Bearer","fixture-"+actor);
            return await client.SendAsync(message);
        }

        async Task<HttpResponseMessage> Post(string path,object body,string? actor)
        {
            using var message=new HttpRequestMessage(HttpMethod.Post,prefix+path){Content=JsonContent.Create(body)};
            if(actor is not null) message.Headers.Authorization=new AuthenticationHeaderValue("Bearer","fixture-"+actor);
            return await client.SendAsync(message);
        }
        static async Task<JsonElement> Read(HttpResponseMessage response,HttpStatusCode expected)
        {
            using(response)
            {
                Assert.Equal(expected,response.StatusCode);
                using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return doc.RootElement.Clone();
            }
        }
    }

    // Test-host-only HTTP adapter. No production route or runtime privilege is added.
    internal static async Task RunMockDeliveryAsync(FinancialAuthorityDatabase database,
        AiAuthorizedActor actorA, AiAuthorizedActor actorB, Func<Task<bool>> check,
        Func<Task> invalidate)
    {
        var builder=WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new Bindings(database,actorA,actorB));
        builder.Services.AddAuthentication("C02Fixture")
            .AddScheme<AuthenticationSchemeOptions,FixtureAuthentication>("C02Fixture",_=>{});
        builder.Services.AddAuthorization();
        var entered=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app=builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapPost("/fixture/contextual/evaluate",async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl="no-store";
            if(context.User.FindFirst("sub")?.Value!=database.SubjectA.ToString("D") ||
                context.User.FindFirst("session_id")?.Value!=database.SessionA.ToString("D") ||
                !await check()) return Results.StatusCode(403);
            entered.TrySetResult(true);
            var content=await response.Task.WaitAsync(context.RequestAborted);
            if(!await check()) return Results.Ok(new {delivered=false,suppressed=true});
            return Results.Ok(new {delivered=true,suppressed=false,content});
        }).RequireAuthorization();
        await app.StartAsync();
        using var client=app.GetTestClient();
        async Task<HttpResponseMessage> Evaluate(string? actor)
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,"/fixture/contextual/evaluate");
            if(actor is not null) request.Headers.Authorization=new AuthenticationHeaderValue("Bearer","fixture-"+actor);
            return await client.SendAsync(request);
        }
        using(var anonymous=await Evaluate(null)) Assert.Equal(HttpStatusCode.Unauthorized,anonymous.StatusCode);
        using(var foreign=await Evaluate("b")) Assert.Equal(HttpStatusCode.Forbidden,foreign.StatusCode);
        var pending=Evaluate("a");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await invalidate();
        }
        finally { response.TrySetResult("fixture-only recommendation"); }
        using var result=await pending;
        Assert.Equal(HttpStatusCode.OK,result.StatusCode);
        Assert.True(result.Headers.CacheControl?.NoStore==true);
        using var json=JsonDocument.Parse(await result.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("delivered").GetBoolean());
        Assert.True(json.RootElement.GetProperty("suppressed").GetBoolean());
        Assert.False(json.RootElement.TryGetProperty("content",out _));
        using(var replay=await Evaluate("a")) Assert.Equal(HttpStatusCode.Forbidden,replay.StatusCode);
        await app.StopAsync();
    }

    private sealed record Bindings(FinancialAuthorityDatabase Database,AiAuthorizedActor ActorA,AiAuthorizedActor ActorB);
    private sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,ILoggerFactory logger,
        UrlEncoder encoder,Bindings bindings):AuthenticationHandler<AuthenticationSchemeOptions>(options,logger,encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var binding=Request.Headers.Authorization.ToString() switch
            {
                "Bearer fixture-a"=>bindings.Database.A,
                "Bearer fixture-b"=>bindings.Database.B,
                _=>null
            };
            if(binding is null) return Task.FromResult(AuthenticateResult.NoResult());
            var claims=new[]{new Claim("sub",binding.Subject.ToString("D")),
                new Claim("role","authenticated"),new Claim("is_anonymous","false"),
                new Claim("session_id",binding.Session.ToString("D")),
                new Claim("exp",DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()
                    .ToString(System.Globalization.CultureInfo.InvariantCulture))};
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(claims,Scheme.Name)),Scheme.Name)));
        }
    }
    private sealed class FixtureCaller(IHttpContextAccessor accessor):ICurrentUser
    {
        public Guid? UserId=>Guid.TryParse(accessor.HttpContext?.User.FindFirst("sub")?.Value,out var id)?id:null;
        public bool IsAuthenticated=>accessor.HttpContext?.User.Identity?.IsAuthenticated==true;
    }
    private sealed class FixtureIdentity(ICurrentUser user,Bindings bindings):IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid candidate)=>user.IsAuthenticated && user.UserId==candidate &&
            (candidate==bindings.Database.SubjectA || candidate==bindings.Database.SubjectB);
    }
    private sealed class FixtureActor(ICurrentUser user,Bindings bindings):IAiActorAuthorization
    {
        public Task<AiAuthorizedActor?> GetAuthorizedActorAsync(AiModule module,CancellationToken cancellationToken=default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<AiAuthorizedActor?>(module!=AiModule.Social || !user.IsAuthenticated?null:
                user.UserId==bindings.Database.SubjectA?bindings.ActorA:
                user.UserId==bindings.Database.SubjectB?bindings.ActorB:null);
        }
    }
    private sealed class FixtureProvider(Bindings bindings):IProviderCurrentSessionReader
    {
        public Task<ProviderCurrentSession> ReadAsync(Guid subject,Guid session,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var valid=(subject==bindings.Database.SubjectA && session==bindings.Database.SessionA) ||
                (subject==bindings.Database.SubjectB && session==bindings.Database.SessionB);
            return Task.FromResult(new ProviderCurrentSession(subject,session,valid,
                DateTimeOffset.UtcNow.AddMinutes(3),"fixture-http"));
        }
    }
}
