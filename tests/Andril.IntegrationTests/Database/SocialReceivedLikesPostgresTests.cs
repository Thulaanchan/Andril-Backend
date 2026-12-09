#nullable enable
using System.Net;
using System.Net.Http.Json;
using Andril.Persistence.DbContexts;
using Andril.Social.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

using System.Data.Common;
using System.Net.Http.Headers;
using Andril.Common.Accounts.Profiles;
using Andril.Persistence.Repositories.Social;
using Andril.Social.Matching;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Andril.API.Controllers.Social;
using System.Reflection;
using Andril.API.Authorization.Social;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using QuestionnaireHarness = Andril.IntegrationTests.Database.SocialQuestionnaireHttpPostgresTests;
using Andril.API.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
namespace Andril.IntegrationTests.Database;

// Uses existing confirmed HTTP fixtures and a restricted
// PostgreSQL role. No hosted Supabase authentication or production grants are claimed.
public sealed partial class SocialMatchingHttpPostgresTests
{
    [LocalPostgresFact]
    public async Task ReceivedLikesFreshExplicitAcknowledgementDisclosesOnlyNewPositiveDecision()
    {
        await using var f = await OpenAsync();
        var sender = await SeedAsync(f); var recipient = await SeedAsync(f);
        using var host = new Host(f); using var a = Client(host,sender); using var b = Client(host,recipient);
        await SetPreferencesAsync(a); await SetPreferencesAsync(b);
        await ReceivedGrants(f);
        Assert.Empty(await ReceivedRead(f,recipient));
        var bad = await Assert.ThrowsAsync<PostgresException>(() => ReceivedAck(f,sender,false));
        Assert.Equal("42501",bad.SqlState);
        var ack = await ReceivedAck(f,sender);
        var repeat = await ReceivedAck(f,sender);
        Assert.Equal(ack,repeat);
        Assert.Equal(TimeSpan.Zero,ack.Time.Offset);
        Assert.Empty(await ReceivedRead(f,recipient));
        Assert.Equal("42501",(await Assert.ThrowsAsync<PostgresException>(() => ReceivedAuthorize(f,recipient,sender,ack.Id))).SqlState);
        await ReceivedAuthorize(f,sender,recipient,ack.Id);
        var item = Assert.Single(await ReceivedRead(f,recipient));
        Assert.Equal(sender.Profile,item.Profile);
        Assert.False(string.IsNullOrWhiteSpace(item.Name));
        Assert.True(item.Time>=ack.Time);
        Assert.Empty(await ReceivedRead(f,sender));
        Assert.Equal("22023",(await Assert.ThrowsAsync<PostgresException>(() => ReceivedAuthorize(f,sender,recipient,ack.Id))).SqlState);
        Assert.Single(await ReceivedRead(f,recipient));
        await Expect(await Like(b,sender),HttpStatusCode.OK);
        Assert.Empty(await ReceivedRead(f,recipient));
        Assert.Single((await Json(await a.GetAsync(MutualConnections))).GetProperty("items").EnumerateArray());
    }

    [LocalPostgresFact]
    public async Task ReceivedLikesLegacyRowsAndOverwrittenPassUncertaintyRemainPrivate()
    {
        await using var f = await OpenAsync();
        var sender = await SeedAsync(f); var recipient = await SeedAsync(f);
        await using var db = f.Database.Open();
        await db.GetService<IMigrator>().MigrateAsync("20261128025149_SocialContextualConsentModuleEpochs");
        await using(var tx=await db.Database.BeginTransactionAsync())
        {
            await ReceivedBind(db,sender,null);
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_social.social_directional_interests(actor_profile_id,target_profile_id,module,is_positive,recorded_at_utc) VALUES({sender.Profile},{recipient.Profile},'social',true,clock_timestamp())");
            await tx.CommitAsync();
        }
        var oldTime=await db.Database.SqlQuery<DateTimeOffset>($"SELECT recorded_at_utc AS \"Value\" FROM andril_social.social_directional_interests WHERE actor_profile_id={sender.Profile}").SingleAsync();
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(oldTime,await db.Database.SqlQuery<DateTimeOffset>($"SELECT recorded_at_utc AS \"Value\" FROM andril_social.social_directional_interests WHERE actor_profile_id={sender.Profile}").SingleAsync());
        using var host=new Host(f); using var a=Client(host,sender); using var b=Client(host,recipient);
        await SetPreferencesAsync(a); await SetPreferencesAsync(b); await ReceivedGrants(f);
        var ack=await ReceivedAck(f,sender);
        Assert.Empty(await ReceivedRead(f,recipient));
        Assert.Equal("22023",(await Assert.ThrowsAsync<PostgresException>(()=>ReceivedAuthorize(f,sender,recipient,ack.Id))).SqlState);
        await Expect(await a.PostAsJsonAsync(Interest,new{targetProfileId=recipient.Profile,isPositive=false}),HttpStatusCode.OK);
        await ReceivedAuthorize(f,sender,recipient,ack.Id);
        Assert.Empty(await ReceivedRead(f,recipient)); // unknown overwritten legacy pass history
        Assert.Equal(1,await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM andril_social.received_like_legacy_pairs").SingleAsync());
    }

    [LocalPostgresFact]
    public async Task ReceivedLikesPriorPassSurvivesOverwriteAndNegativeDecisionStaysPrivate()
    {
        await using var f=await OpenAsync();var sender=await SeedAsync(f);var recipient=await SeedAsync(f);
        using var host=new Host(f);using var a=Client(host,sender);using var b=Client(host,recipient);
        await SetPreferencesAsync(a);await SetPreferencesAsync(b);await ReceivedGrants(f);
        await Expect(await b.PostAsJsonAsync(Interest,new{targetProfileId=sender.Profile,isPositive=false}),HttpStatusCode.OK);
        var ack=await ReceivedAck(f,sender);await ReceivedAuthorize(f,sender,recipient,ack.Id);
        Assert.Empty(await ReceivedRead(f,recipient));Assert.Empty(await ReceivedRead(f,sender));
        await using var db=f.Database.Open();
        Assert.Equal(1,await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM andril_social.social_pass_history WHERE actor_profile_id={recipient.Profile} AND target_profile_id={sender.Profile}").SingleAsync());
        await Expect(await Like(b,sender),HttpStatusCode.OK);
        Assert.Equal(1,await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM andril_social.social_pass_history WHERE actor_profile_id={recipient.Profile} AND target_profile_id={sender.Profile}").SingleAsync());
    }

    [LocalPostgresFact]
    public async Task ReceivedLikesBlockUnblockAndModuleReactivationCannotResurrectStaleGrant()
    {
        await using var f=await OpenAsync();var sender=await SeedAsync(f);var recipient=await SeedAsync(f);
        using var host=new Host(f);using var a=Client(host,sender);using var b=Client(host,recipient);
        await SetPreferencesAsync(a);await SetPreferencesAsync(b);await ReceivedGrants(f);
        var ack=await ReceivedAck(f,sender);await ReceivedAuthorize(f,sender,recipient,ack.Id);
        Assert.Single(await ReceivedRead(f,recipient));
        await Expect(await b.PutAsync($"{Social}/safety/blocks/{sender.Profile}",null),HttpStatusCode.NoContent);
        Assert.Empty(await ReceivedRead(f,recipient));
        await Expect(await b.DeleteAsync($"{Social}/safety/blocks/{sender.Profile}"),HttpStatusCode.NoContent);
        Assert.Empty(await ReceivedRead(f,recipient));
        await using var db=f.Database.Open();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_identity.account_module_lifecycles SET state='inactive',revision=revision+1,state_changed_at_utc=clock_timestamp() WHERE account_id={sender.Account} AND module='social'");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_identity.account_module_lifecycles SET state='active',revision=revision+1,state_changed_at_utc=clock_timestamp() WHERE account_id={sender.Account} AND module='social'");
        Assert.Empty(await ReceivedRead(f,recipient));
        var renewed=await ReceivedAck(f,sender);Assert.NotEqual(ack.Id,renewed.Id);
    }

    [LocalPostgresFact]
    public async Task ReceivedLikesRuntimeCannotReadForgeOrRewriteDisclosureEvidence()
    {
        await using var f=await OpenAsync();var actor=await SeedAsync(f);
        Assert.Equal("42501",(await Assert.ThrowsAsync<PostgresException>(()=>ReceivedAck(f,actor))).SqlState);
        await ReceivedGrants(f);
        var ack=await ReceivedAck(f,actor);
        await using var db=f.Database.Open();
        await using(var tx=await db.Database.BeginTransactionAsync())
        {
            await ReceivedBind(db,actor,f.Role);
            Assert.Equal("42501",(await Assert.ThrowsAsync<PostgresException>(()=>db.Database.ExecuteSqlRawAsync("SELECT * FROM andril_social.social_interest_disclosures"))).SqlState);
            await tx.RollbackAsync();
        }
        Assert.Equal("42501",(await Assert.ThrowsAsync<PostgresException>(()=>db.Database.ExecuteSqlRawAsync("UPDATE andril_social.social_disclosure_acknowledgements SET acknowledged_at_utc=clock_timestamp()"))).SqlState);
        Assert.Equal(ack,await ReceivedAck(f,actor));
    }

    [LocalPostgresFact]
    public async Task ReceivedLikesDisclosureRollbackAndPaginationValidationAreAtomic()
    {
        await using var f=await OpenAsync();var sender=await SeedAsync(f);var recipient=await SeedAsync(f);
        using var host=new Host(f);using var a=Client(host,sender);using var b=Client(host,recipient);
        await SetPreferencesAsync(a);await SetPreferencesAsync(b);await ReceivedGrants(f);
        var ack=await ReceivedAck(f,sender);
        await using(var db=f.Database.Open())
        await using(var tx=await db.Database.BeginTransactionAsync())
        {
            await ReceivedBind(db,sender,f.Role);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT andril_social.authorize_received_like({sender.Profile},{recipient.Profile},{ack.Id},{SocialReceivedLikesPolicy.Version})");
            await tx.RollbackAsync();
        }
        Assert.Empty(await ReceivedRead(f,recipient));
        await ReceivedAuthorize(f,sender,recipient,ack.Id);
        Assert.Single(await ReceivedRead(f,recipient));
        foreach(var limit in new[]{0,51})
            Assert.Equal("22023",(await Assert.ThrowsAsync<PostgresException>(()=>ReceivedRead(f,recipient,limit))).SqlState);
    }

    private static async Task ReceivedGrants(SocialLifecycleDatabase f)
    {
        var role=new NpgsqlCommandBuilder().QuoteIdentifier(f.Role);await using var db=f.Database.Open();
        await db.Database.ExecuteSqlRawAsync("GRANT EXECUTE ON FUNCTION andril_social.acknowledge_received_like_disclosure(uuid,text,boolean),andril_social.authorize_received_like(uuid,uuid,uuid,text),andril_social.read_received_likes(uuid,timestamptz,uuid,integer) TO "+role);
    }
    private static Task ReceivedBind(SocialDbContext db,SocialLifecycleDatabase.Actor actor,string? role)=>
        role is null
        ? db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('andril.subject',{actor.Subject.ToString()},true),set_config('andril.account',{actor.Account.ToString()},true),set_config('andril.module','social',true)")
        : db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('andril.subject',{actor.Subject.ToString()},true),set_config('andril.account',{actor.Account.ToString()},true),set_config('andril.module','social',true),set_config('role',{role},true)");
    private static async Task<ReceivedAckRow> ReceivedAck(SocialLifecycleDatabase f,SocialLifecycleDatabase.Actor actor,bool acknowledged=true)
    {
        await using var db=f.Database.Open();await using var tx=await db.Database.BeginTransactionAsync();await ReceivedBind(db,actor,f.Role);
        var result=await db.Database.SqlQuery<ReceivedAckRow>($"SELECT id AS \"Id\",policy_version AS \"Version\",acknowledged_at_utc AS \"Time\",revision AS \"Revision\" FROM andril_social.acknowledge_received_like_disclosure({actor.Profile},{SocialReceivedLikesPolicy.Version},{acknowledged})").SingleAsync();
        await tx.CommitAsync();return result;
    }
    private static async Task ReceivedAuthorize(SocialLifecycleDatabase f,SocialLifecycleDatabase.Actor actor,SocialLifecycleDatabase.Actor target,Guid ack)
    {
        await using var db=f.Database.Open();await using var tx=await db.Database.BeginTransactionAsync();await ReceivedBind(db,actor,f.Role);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT andril_social.authorize_received_like({actor.Profile},{target.Profile},{ack},{SocialReceivedLikesPolicy.Version})");await tx.CommitAsync();
    }
    private static async Task<ReceivedRow[]> ReceivedRead(SocialLifecycleDatabase f,SocialLifecycleDatabase.Actor actor,int limit=20)
    {
        await using var db=f.Database.Open();await using var tx=await db.Database.BeginTransactionAsync();await ReceivedBind(db,actor,f.Role);
        var result=await db.Database.SqlQuery<ReceivedRow>($"SELECT profile_id AS \"Profile\",display_name AS \"Name\",liked_at_utc AS \"Time\" FROM andril_social.read_received_likes({actor.Profile},NULL,NULL,{limit})").ToArrayAsync();await tx.CommitAsync();return result;
    }
    private sealed record ReceivedAckRow(Guid Id,string Version,DateTimeOffset Time,Guid Revision);
    private sealed record ReceivedRow(Guid Profile,string Name,DateTimeOffset Time);
}
public sealed partial class SocialMatchingHttpPostgresTests
{
    private const string ActualReceived="/api/v1/social/relationships/received-likes";
    private const string ActualAcknowledgement="/api/v1/social/relationships/disclosure-acknowledgements";

    private static async Task<Guid> ActualAck(HttpClient actor)
    {
        var body=await Json(await actor.PostAsJsonAsync(ActualAcknowledgement,new{policyVersion=SocialReceivedLikesPolicy.Version,acknowledged=true}));
        Assert.Equal(SocialReceivedLikesPolicy.SenderNotice,body.GetProperty("notice").GetString());
        Assert.Equal(SocialReceivedLikesPolicy.Version,body.GetProperty("policyVersion").GetString());
        Assert.Equal(DateTimeKind.Utc,body.GetProperty("acknowledgedAtUtc").GetDateTime().Kind);
        return body.GetProperty("acknowledgementId").GetGuid();
    }
    [LocalPostgresFact] public async Task ReceivedLikesHttpExplicitAckAndMinimalNewPositiveDisclosure()
    {
        await using var f=await OpenAsync();var sender=await SeedAsync(f);var recipient=await SeedAsync(f);await ReceivedGrants(f);
        using var original=new Host(f);using var host=new ReceivedEnabledHost(f);using var a=RepoProbeClient(host,sender);using var b=RepoProbeClient(host,recipient);
        await SetPreferencesAsync(a);await SetPreferencesAsync(b);var ack=await ActualAck(a);Assert.Equal(ack,await ActualAck(a));
        Assert.Empty((await Json(await b.GetAsync(ActualReceived))).GetProperty("items").EnumerateArray());
        await Expect(await RepoProbeLike(a,recipient,ack),HttpStatusCode.OK);
        using var response=await b.GetAsync(ActualReceived);Assert.True(response.Headers.CacheControl?.NoStore);
        var page=await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();var card=Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(new[]{"displayName","likedAtUtc","profileId"},card.EnumerateObject().Select(p=>p.Name).Order(StringComparer.Ordinal));Assert.Equal(sender.Profile,card.GetProperty("profileId").GetGuid());
        Assert.Empty((await Json(await a.GetAsync(ActualReceived))).GetProperty("items").EnumerateArray());
    }
    [LocalPostgresFact] public async Task ReceivedLikesHttpDefaultUnmappedAndConfirmedSocialScopeRequired()
    {
        await using var f=await OpenAsync();var active=await SeedAsync(f);var inactive=await SeedAsync(f,active:false);var minor=await SeedAsync(f,minor:true);var hobbies=await SeedAsync(f,module:"hobbies");await ReceivedGrants(f);
        using var original=new Host(f);using var disabled=Client(original,active);using var absent=await disabled.GetAsync(ActualReceived);Assert.Contains(absent.StatusCode,new[]{HttpStatusCode.NotFound,HttpStatusCode.MethodNotAllowed});
        using var host=new ReceivedEnabledHost(f);using var anonymous=host.CreateClient(new WebApplicationFactoryClientOptions{BaseAddress=new Uri("https://localhost")});await Expect(await anonymous.GetAsync(ActualReceived),HttpStatusCode.Unauthorized);
        foreach(var actor in new[]{inactive,minor,hobbies}){using var denied=RepoProbeClient(host,actor);await Expect(await denied.GetAsync(ActualReceived),HttpStatusCode.Forbidden);}
        using var unconfirmed=host.CreateClient(new WebApplicationFactoryClientOptions{BaseAddress=new Uri("https://localhost")});unconfirmed.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer","unconfirmed-"+active.Subject);await Expect(await unconfirmed.GetAsync(ActualReceived),HttpStatusCode.Forbidden);
    }
    [LocalPostgresFact] public async Task ReceivedLikesHttpStrictAckAndPageInputCannotInferConsent()
    {
        await using var f=await OpenAsync();var actor=await SeedAsync(f);await ReceivedGrants(f);using var original=new Host(f);using var host=new ReceivedEnabledHost(f);using var a=RepoProbeClient(host,actor);
        foreach(var body in new object[]{new{policyVersion=SocialReceivedLikesPolicy.Version,acknowledged=false},new{policyVersion="old",acknowledged=true},new{policyVersion=SocialReceivedLikesPolicy.Version,acknowledged=true,profileId=actor.Profile},new{policyVersion=SocialReceivedLikesPolicy.Version}})
            await Expect(await a.PostAsJsonAsync(ActualAcknowledgement,body),HttpStatusCode.BadRequest);
        foreach(var query in new[]{"?limit=0","?limit=51","?limit=1&limit=2","?cursor=","?cursor=invalid","?limit=abc"})await Expect(await a.GetAsync(ActualReceived+query),HttpStatusCode.BadRequest);
        await using var db=f.Database.Open();Assert.Equal(0,await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM andril_social.social_disclosure_acknowledgements").SingleAsync());
    }
    [LocalPostgresFact] public async Task ReceivedLikesHttpOwnedOpaquePaginationAndForeignCursor()
    {
        await using var f=await OpenAsync();var recipient=await SeedAsync(f);var first=await SeedAsync(f);var second=await SeedAsync(f);await ReceivedGrants(f);
        using var original=new Host(f);using var host=new ReceivedEnabledHost(f);using var r=RepoProbeClient(host,recipient);using var a=RepoProbeClient(host,first);using var b=RepoProbeClient(host,second);
        await SetPreferencesAsync(r);await SetPreferencesAsync(a);await SetPreferencesAsync(b);await Expect(await RepoProbeLike(a,recipient,await ActualAck(a)),HttpStatusCode.OK);await Expect(await RepoProbeLike(b,recipient,await ActualAck(b)),HttpStatusCode.OK);
        var page=await Json(await r.GetAsync(ActualReceived+"?limit=1&ownerProfileId="+first.Profile));var card=Assert.Single(page.GetProperty("items").EnumerateArray());var cursor=page.GetProperty("nextCursor").GetString();Assert.Equal(34,cursor!.Length);
        var next=await Json(await r.GetAsync(ActualReceived+"?limit=1&cursor="+cursor));Assert.NotEqual(card.GetProperty("profileId").GetGuid(),Assert.Single(next.GetProperty("items").EnumerateArray()).GetProperty("profileId").GetGuid());Assert.Equal(System.Text.Json.JsonValueKind.Null,next.GetProperty("nextCursor").ValueKind);
        await Expect(await r.GetAsync(SentLikes+"?cursor="+cursor),HttpStatusCode.BadRequest);
    }
}

public sealed partial class SocialMatchingHttpPostgresTests
{
    [LocalPostgresFact] public async Task ReceivedLikesHttpRequiresCompletePositiveEvidenceAndPreservesLegacyPrivacy()
    {
        await using var f=await OpenAsync();var sender=await SeedAsync(f);var recipient=await SeedAsync(f);await ReceivedGrants(f);
        using var original=new Host(f);using var disabled=Client(original,sender);await SetPreferencesAsync(disabled);
        await Expect(await disabled.PostAsJsonAsync(Interest,new{targetProfileId=recipient.Profile,isPositive=true,disclosureAcknowledgementId=Guid.NewGuid(),disclosurePolicyVersion=SocialReceivedLikesPolicy.Version}),HttpStatusCode.BadRequest);
        Assert.Equal((0L,0L),await RelationshipCounts(f));
        using var host=new ReceivedEnabledHost(f);using var a=RepoProbeClient(host,sender);using var b=RepoProbeClient(host,recipient);await SetPreferencesAsync(b);var ack=await ActualAck(a);
        foreach(var payload in new object[]{new{targetProfileId=recipient.Profile,isPositive=false,disclosureAcknowledgementId=ack,disclosurePolicyVersion=SocialReceivedLikesPolicy.Version},new{targetProfileId=recipient.Profile,isPositive=true,disclosureAcknowledgementId=ack},new{targetProfileId=recipient.Profile,isPositive=true,disclosurePolicyVersion=SocialReceivedLikesPolicy.Version}})
            await Expect(await a.PostAsJsonAsync(Interest,payload),HttpStatusCode.BadRequest);
        Assert.Equal((0L,0L),await RelationshipCounts(f));
        await Expect(await Like(a,recipient),HttpStatusCode.OK);
        Assert.Empty((await Json(await b.GetAsync(ActualReceived))).GetProperty("items").EnumerateArray());
        await Expect(await RepoProbeLike(a,recipient,ack),HttpStatusCode.BadRequest);
        Assert.Empty((await Json(await b.GetAsync(ActualReceived))).GetProperty("items").EnumerateArray());
    }
}
public sealed partial class SocialMatchingHttpPostgresTests
{
    private sealed class ReceivedEnabledHost(SocialLifecycleDatabase database, bool enabled = true, DbCommandInterceptor? pause = null, bool questionnaire = false, bool interestSelections = false, bool personality = false, string? groupRole = null)
        : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            var settings = SocialMatchingRuntimeCompositionTests.Settings(database);
            settings["SocialMatching:EnablePersistence"] = enabled.ToString();
            settings["SocialMatching:EnableReceivedLikes"] = "true";
            settings["SocialMatching:EnableInterestSelections"] = interestSelections.ToString();
            settings["SocialMatching:EnablePersonality"] = personality.ToString();
            settings["SocialQuestionnaire:EnablePersistence"] = questionnaire.ToString();
            settings["SocialQuestionnaire:RuntimeRole"] = database.Role;
            if (groupRole is not null)
            {
                settings["SharedGroups:EnablePersistence"] = "true";
                settings["SharedGroups:EnableLearning"] = "true";
                settings["SharedGroups:EnableHobbies"] = "true";
                settings["SharedGroups:EnableSocial"] = "true";
                settings["SharedGroups:RuntimeRole"] = groupRole;
            }
            foreach (var (name, version) in new[] { ("Terms", "fixture-terms-v1"), ("Privacy", "fixture-privacy-v1"), ("CommunityGuidelines", "fixture-community-v1") })
            {
                settings[$"AccountPolicies:{name}:Version"] = version;
                settings[$"AccountPolicies:{name}:Language"] = "en";
                settings[$"AccountPolicies:{name}:Url"] = $"https://example.invalid/{name}";
            }
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(settings));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                const string scheme = "MatchingFixture";
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = scheme;
                    options.DefaultChallengeScheme = scheme;
                    options.DefaultForbidScheme = scheme;
                }).AddScheme<AuthenticationSchemeOptions, QuestionnaireHarness.FixtureAuthentication>(scheme, _ => { });
                services.RemoveAll<ISupabaseUserVerifier>();
                services.AddSingleton<ISupabaseUserVerifier, QuestionnaireHarness.FixtureConfirmation>();
                services.AddSingleton<IStartupFilter, QuestionnaireHarness.Loopback>();
                if (pause is not null) services.ConfigureDbContext<SocialDbContext>(options => options.AddInterceptors(pause));
            });
        }
    }


}

public sealed partial class SocialMatchingHttpPostgresTests
{
    private static HttpClient RepoProbeClient(WebApplicationFactory<Program> host, SocialLifecycleDatabase.Actor actor)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "confirmed-" + actor.Subject);
        return client;
    }
    private static Task<HttpResponseMessage> RepoProbeLike(HttpClient client, SocialLifecycleDatabase.Actor target, Guid ack) =>
        client.PostAsJsonAsync(Interest, new { targetProfileId = target.Profile, isPositive = true,
            disclosureAcknowledgementId = ack, disclosurePolicyVersion = SocialReceivedLikesPolicy.Version });
}public sealed partial class SocialMatchingHttpPostgresTests
{
    [LocalPostgresFact]
    public async Task ReceivedLikesConcurrentAcknowledgementsShareEvidenceAndFreshPositiveCommitsOnce()
    {
        await using var f = await OpenAsync();
        var sender = await SeedAsync(f); var recipient = await SeedAsync(f);
        var concurrentRecipient = await SeedAsync(f);
        await ReceivedGrants(f);
        using var host = new ReceivedEnabledHost(f);
        using var a = RepoProbeClient(host, sender); using var b = RepoProbeClient(host, recipient);
        await SetPreferencesAsync(a); await SetPreferencesAsync(b);
        var evidence = await Task.WhenAll(ActualAck(a), ActualAck(a));
        Assert.Equal(evidence[0], evidence[1]);
        var attempts = await Task.WhenAll(RepoProbeLike(a, recipient, evidence[0]), RepoProbeLike(a, recipient, evidence[1]));
        Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.BadRequest);
        foreach (var response in attempts) response.Dispose();
        Assert.Single((await Json(await b.GetAsync(ActualReceived))).GetProperty("items").EnumerateArray());
        await using var db = f.Database.Open();
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM andril_social.social_interest_disclosures").SingleAsync());
        Assert.Equal((1L, 0L), await RelationshipCounts(f));
        using var concurrentReader = RepoProbeClient(host, concurrentRecipient);
        await SetPreferencesAsync(concurrentReader);
        var acknowledgementDuringInterest = ActualAck(a);
        var interestDuringAcknowledgement = RepoProbeLike(a, concurrentRecipient, evidence[0]);
        await Task.WhenAll(acknowledgementDuringInterest, interestDuringAcknowledgement);
        Assert.Equal(evidence[0], await acknowledgementDuringInterest);
        await Expect(await interestDuringAcknowledgement, HttpStatusCode.OK);
        Assert.Equal(sender.Profile, Assert.Single((await Json(await concurrentReader.GetAsync(ActualReceived)))
            .GetProperty("items").EnumerateArray()).GetProperty("profileId").GetGuid());
        Assert.Equal(2, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM andril_social.social_interest_disclosures").SingleAsync());
        Assert.Equal((2L, 0L), await RelationshipCounts(f));
    }

    [LocalPostgresFact]
    public async Task ReceivedLikesQueryWaitsForBlockCommitAndCancellationReleasesRead()
    {
        await using var f = await OpenAsync();
        var sender = await SeedAsync(f); var recipient = await SeedAsync(f);
        await ReceivedGrants(f);
        using var host = new ReceivedEnabledHost(f);
        using var a = RepoProbeClient(host, sender); using var b = RepoProbeClient(host, recipient);
        await SetPreferencesAsync(a); await SetPreferencesAsync(b);
        await Expect(await RepoProbeLike(a, recipient, await ActualAck(a)), HttpStatusCode.OK);
        var first = new ListLockObserved(); var second = new ListLockObserved();
        using var firstHost = new ReceivedEnabledHost(f, pause: first);
        using var secondHost = new ReceivedEnabledHost(f, pause: second);
        using var firstReader = RepoProbeClient(firstHost, recipient);
        using var secondReader = RepoProbeClient(secondHost, recipient);
        await using var writer = f.Database.Open();
        await using var transaction = await writer.Database.BeginTransactionAsync();
        await ReceivedBind(writer, sender, null);
        await writer.Database.ExecuteSqlInterpolatedAsync($"SELECT andril_social.set_social_block({recipient.Profile},true)");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var queued = firstReader.GetAsync(ActualReceived, cancel.Token);
        await first.Entered.Task.WaitAsync(deadline.Token); Assert.False(queued.IsCompleted);
        await cancel.CancelAsync(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        var fresh = secondReader.GetAsync(ActualReceived, deadline.Token);
        await second.Entered.Task.WaitAsync(deadline.Token); Assert.False(fresh.IsCompleted);
        await transaction.CommitAsync(deadline.Token);
        Assert.Empty((await Json(await fresh)).GetProperty("items").EnumerateArray());
        await Expect(await a.DeleteAsync($"{Social}/safety/blocks/{recipient.Profile}"), HttpStatusCode.NoContent);
        Assert.Empty((await Json(await b.GetAsync(ActualReceived))).GetProperty("items").EnumerateArray());
    }

    [LocalPostgresFact]
    public async Task ReceivedLikesRestrictionRemovalAndDeactivationCannotResurrectDisclosure()
    {
        await using var f = await OpenAsync();
        var sender = await SeedAsync(f); var recipient = await SeedAsync(f);
        await ReceivedGrants(f);
        using var host = new ReceivedEnabledHost(f);
        using var a = RepoProbeClient(host, sender); using var b = RepoProbeClient(host, recipient);
        await SetPreferencesAsync(a); await SetPreferencesAsync(b);
        await Expect(await RepoProbeLike(a, recipient, await ActualAck(a)), HttpStatusCode.OK);
        Assert.Single((await Json(await b.GetAsync(ActualReceived))).GetProperty("items").EnumerateArray());
        await using var db = f.Database.Open();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_social.social_moderation_grants(account_id) VALUES ({recipient.Account})");
        var restriction = $"{Social}/safety/restrictions/{sender.Profile}";
        await Expect(await b.PutAsJsonAsync(restriction, new { restricted = true }), HttpStatusCode.NoContent);
        Assert.Empty((await Json(await b.GetAsync(ActualReceived))).GetProperty("items").EnumerateArray());
        await Expect(await b.PutAsJsonAsync(restriction, new { restricted = false }), HttpStatusCode.NoContent);
        Assert.Empty((await Json(await b.GetAsync(ActualReceived))).GetProperty("items").EnumerateArray());
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE andril_identity.account_module_lifecycles SET state='inactive',revision=revision+1,state_changed_at_utc=clock_timestamp() WHERE account_id={sender.Account} AND module='social'");
        Assert.Empty((await Json(await b.GetAsync(ActualReceived))).GetProperty("items").EnumerateArray());
        await Expect(await a.GetAsync(ActualReceived), HttpStatusCode.Forbidden);
    }

    [LocalPostgresFact]
    public async Task ReceivedLikesFreeAndPremiumRecipientsUseSameDisclosureAuthority()
    {
        await using var f = await OpenAsync();
        var sender = await SeedAsync(f); var free = await SeedAsync(f); var premium = await SeedAsync(f);
        await using (var economy = new EconomyDbContext(new DbContextOptionsBuilder<EconomyDbContext>()
            .UseNpgsql(f.Database.ConnectionString, o => o.MigrationsHistoryTable(EconomyDbContextFactory.MigrationsHistoryTableName, "andril_economy")).Options))
        {
            await economy.Database.MigrateAsync();
            await economy.Database.ExecuteSqlRawAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "install-canonical-entitlements.sql")));
            var expiry = DateTimeOffset.UtcNow.AddDays(1);
            await economy.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO andril_economy.premium_entitlements(account_id,tier,is_active,expires_at_utc,provider,created_at_utc,updated_at_utc) VALUES({premium.Account},1,true,{expiry},'isolated-fixture',clock_timestamp(),clock_timestamp())");
        }
        await ReceivedGrants(f);
        using var host = new ReceivedEnabledHost(f);
        using var a = RepoProbeClient(host, sender); using var b = RepoProbeClient(host, free); using var c = RepoProbeClient(host, premium);
        await SetPreferencesAsync(a); await SetPreferencesAsync(b); await SetPreferencesAsync(c);
        var ack = await ActualAck(a);
        await Expect(await RepoProbeLike(a, free, ack), HttpStatusCode.OK);
        await Expect(await RepoProbeLike(a, premium, ack), HttpStatusCode.OK);
        foreach (var recipient in new[] { b, c })
            Assert.Equal(sender.Profile, Assert.Single((await Json(await recipient.GetAsync(ActualReceived))).GetProperty("items").EnumerateArray()).GetProperty("profileId").GetGuid());
        Assert.Equal((2L, 0L), await RelationshipCounts(f));
    }
}
public sealed partial class SocialMatchingHttpPostgresTests
{
    private static WebApplicationFactory<Program> ReceivedRuntimeHost(SocialLifecycleDatabase database)=>new ReceivedEnabledHost(database);
    [LocalPostgresFact] public async Task ReceivedLikesRuntimeMissingFunctionGrantsRejectStartup()
    {
        await using var f=await OpenAsync();using var original=new Host(f);using var host=ReceivedRuntimeHost(f);
        var error=Assert.Throws<InvalidOperationException>(()=>host.CreateClient());Assert.Contains("Received Likes",error.Message);
    }
    [LocalPostgresFact] public async Task ReceivedLikesRuntimeRestrictedFunctionsComposeExistingRepositoryWithExplicitRoutes()
    {
        await using var f=await OpenAsync();await ReceivedGrants(f);using var original=new Host(f);using var host=ReceivedRuntimeHost(f);using var client=host.CreateClient();
        using var scope=host.Services.CreateScope();var repo=scope.ServiceProvider.GetRequiredService<ISocialReceivedLikesRepository>();Assert.Same(scope.ServiceProvider.GetRequiredService<PostgresSocialRelationshipTransactionRepository>(),repo);Assert.NotNull(scope.ServiceProvider.GetRequiredService<SocialReceivedLikesAccessService>());
        Assert.Contains(host.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints.OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>(),e=>e.RoutePattern.RawText?.Contains("received-likes",StringComparison.Ordinal)==true);
    }
    [LocalPostgresFact] public async Task ReceivedLikesRuntimeDirectEvidenceTablePrivilegeRejectsStartup()
    {
        await using var f=await OpenAsync();await ReceivedGrants(f);await using(var db=f.Database.Open())await db.Database.ExecuteSqlRawAsync("GRANT SELECT ON andril_social.social_interest_disclosures TO "+new NpgsqlCommandBuilder().QuoteIdentifier(f.Role));
        using var original=new Host(f);using var host=ReceivedRuntimeHost(f);var error=Assert.Throws<InvalidOperationException>(()=>host.CreateClient());Assert.Contains("Received Likes",error.Message);
    }
}
public sealed partial class SocialMatchingHttpPostgresTests
{
    [LocalPostgresFact]
    public async Task ReceivedLikesEnabledM5OpenApiAddsOnlyAcknowledgementAndReceivedPage()
    {
        await using var f = await OpenAsync();
        await using var groups = await SharedGroupsDatabase.CreateAsync(sharedDatabase: f.Database);
        await GrantCombinedMatchingAsync(f); await ReceivedGrants(f);
        using var host = new ReceivedEnabledHost(f, questionnaire: true, interestSelections: true, personality: true, groupRole: groups.Role);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var document = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/openapi/v1.json");
        var methods = new HashSet<string>(StringComparer.Ordinal) { "get", "post", "put", "patch", "delete" };
        var operations = document.GetProperty("paths").EnumerateObject()
            .Where(p => p.Name.StartsWith("/api/v1/social/", StringComparison.Ordinal)
                || p.Name == "/api/v1/groups" || p.Name.StartsWith("/api/v1/groups/", StringComparison.Ordinal))
            .SelectMany(p => p.Value.EnumerateObject().Where(m => methods.Contains(m.Name)).Select(m => $"{m.Name} {p.Name.TrimEnd('/')}"))
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(42, operations.Length);
        Assert.Contains("get /api/v1/social/relationships/received-likes", operations);
        Assert.Contains("post /api/v1/social/relationships/disclosure-acknowledgements", operations);
        Assert.DoesNotContain(operations, p => p.Contains("/chat", StringComparison.OrdinalIgnoreCase) || p.Contains("/call", StringComparison.OrdinalIgnoreCase));
        var schema = document.GetProperty("components").GetProperty("schemas");
        var card = schema.EnumerateObject().Single(p => p.Name.EndsWith("SocialReceivedLike", StringComparison.Ordinal)).Value.GetProperty("properties");
        Assert.Equal(new[] { "displayName", "likedAtUtc", "profileId" }, card.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }
}