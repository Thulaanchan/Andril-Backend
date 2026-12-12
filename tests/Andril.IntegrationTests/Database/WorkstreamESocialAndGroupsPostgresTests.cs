using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.AI.Recommendations;
using Andril.AI.Services;
using Andril.API.Authentication;
using Andril.API.Authorization.Groups;
using Andril.API.Authorization.Social;
using Andril.API.Extensions;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Moderation;
using Andril.Groups.Entities;
using Andril.Groups.Lifecycle;
using Andril.Groups.Policies;
using Andril.Groups.Services;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.AI;
using Andril.Persistence.Repositories.Common;
using Andril.Persistence.Repositories.Groups;
using Andril.Persistence.Repositories.Social;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;
using QuestionnaireHarness = Andril.IntegrationTests.Database.SocialQuestionnaireHttpPostgresTests;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamESocialAndGroupsPostgresTests
{
    [Fact]
    public void SocialDbContext_And_GroupsDbContext_HaveNoPendingModelChanges()
    {
        var socialOptions = new DbContextOptionsBuilder<SocialDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_model_check;Username=unused")
            .Options;
        using var socialDb = new SocialDbContext(socialOptions);
        Assert.False(socialDb.Database.HasPendingModelChanges());

        var socialRuntimeOptions = new DbContextOptionsBuilder<SocialRuntimeDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_model_check;Username=unused")
            .Options;
        using var socialRuntimeDb = new SocialRuntimeDbContext(socialRuntimeOptions);
        Assert.False(socialRuntimeDb.Database.HasPendingModelChanges());

        var groupsOptions = new DbContextOptionsBuilder<GroupsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_model_check;Username=unused")
            .Options;
        using var groupsDb = new GroupsDbContext(groupsOptions);
        Assert.False(groupsDb.Database.HasPendingModelChanges());
    }

    [LocalPostgresFact]
    public async Task SocialMatching_ExplicitSqlEligibilityProjectionAndPersonalityOptionality_Enforce18PlusOptInAndHomeIndependence()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        await MigrateSocialRuntimeAsync(store);
        await SocialMatchingRuntimeCompositionTests.GrantMatchingAsync(store);
        await GrantExplicitEligibilityAsync(store);

        var adultOptedInCaller = await CreateSocialActorAsync(store, adult: true);
        var adultOptedInCandidate = await CreateSocialActorAsync(store, adult: true);
        var underageCandidate = await CreateSocialActorAsync(store, adult: false);

        using var host = new SocialHttpHost(
            store,
            explicitEligibility: true,
            personality: false,
            abuseReporting: false,
            contextualAi: false);

        using var callerClient = ClientFor(host, adultOptedInCaller);
        using var candidateClient = ClientFor(host, adultOptedInCandidate);
        using var underageClient = ClientFor(host, underageCandidate);

        // Configure discovery without completing any personality questionnaire (B03-T22):
        await SetMatchingPreferencesAndLocationAsync(callerClient);
        await SetMatchingPreferencesAndLocationAsync(candidateClient);

        // Home admission & private profile read succeeds even with EnablePersonality=false & no questionnaire:
        using var profileResponse = await callerClient.GetAsync("/api/v1/account/profiles/social");
        Assert.Equal(HttpStatusCode.OK, profileResponse.StatusCode);

        // Explore works with explicit SQL eligibility projection and without personality questionnaire:
        using var exploreResponse = await callerClient.GetAsync("/api/v1/social/explore?limit=10&rotationOffset=0");
        Assert.Equal(HttpStatusCode.OK, exploreResponse.StatusCode);
        var cards = await exploreResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Single(cards.EnumerateArray());
        Assert.Equal(adultOptedInCandidate.Profile, cards[0].GetProperty("candidateProfileId").GetGuid());

        // Underage caller/candidate cannot enter Social Explore:
        using var underageExplore = await underageClient.GetAsync("/api/v1/social/explore?limit=10&rotationOffset=0");
        Assert.Equal(HttpStatusCode.Forbidden, underageExplore.StatusCode);

        // Verify direct PostgresSocialMatchingEvidenceProvider reads explicit SQL eligibility flags cleanly:
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var accounts = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            var reader = new PostgresSocialMatchingEvidenceReader(
                new PostgresSocialQuestionnaireLifecycleRepository(
                    accounts,
                    new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(store.Database.ConnectionString).Options,
                    new TestCurrentUser(adultOptedInCaller.Subject),
                    store.Role),
                includeInterests: false,
                includePersonality: false,
                includeEligibilityProjection: true);

            var rows = await new PrivateProfileRepository(accounts).WithAuthorizedProfileAsync(
                adultOptedInCaller.Account,
                "social",
                _ => { },
                _ => reader.ReadAsync(adultOptedInCaller.Profile, adultOptedInCandidate.Profile, 10, CancellationToken.None),
                CancellationToken.None);

            var projected = Assert.Single(rows);
            Assert.True(projected.IsOptedIn);
            Assert.True(projected.IsActive);
            Assert.False(projected.IsBlockedByCaller);
            Assert.False(projected.IsCallerBlockedByCandidate);
        }

        // Personality endpoint remains disabled when EnablePersonality=false:
        using var personalityDisabled = await callerClient.GetAsync("/api/v1/social/matching/personality/me");
        Assert.Equal(HttpStatusCode.NotFound, personalityDisabled.StatusCode);

        // With EnablePersonality=true, explore STILL works when questionnaire is uncompleted:
        await GrantPersonalityAsync(store);
        using var personalityHost = new SocialHttpHost(
            store,
            explicitEligibility: true,
            personality: true,
            abuseReporting: false,
            contextualAi: false);
        using var callerPersonalityClient = ClientFor(personalityHost, adultOptedInCaller);
        using var exploreWithPersonality = await callerPersonalityClient.GetAsync("/api/v1/social/explore?limit=10&rotationOffset=0");
        Assert.Equal(HttpStatusCode.OK, exploreWithPersonality.StatusCode);
        var cards2 = await exploreWithPersonality.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Single(cards2.EnumerateArray());
    }

    [LocalPostgresFact]
    public async Task SocialAbuseReporting_EnforcesRestrictedRoleOwnershipAndCrossAccountIsolation()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        await MigrateSocialRuntimeAsync(store);
        await SocialMatchingRuntimeCompositionTests.GrantMatchingAsync(store);
        await GrantAbuseReportingAsync(store);

        var reporter = await CreateSocialActorAsync(store, adult: true);
        var reported = await CreateSocialActorAsync(store, adult: true);
        var bystander = await CreateSocialActorAsync(store, adult: true);

        using var host = new SocialHttpHost(
            store,
            explicitEligibility: false,
            personality: false,
            abuseReporting: true,
            contextualAi: false);

        using var reporterClient = ClientFor(host, reporter);
        using var bystanderClient = ClientFor(host, bystander);

        // Self-reporting must be rejected (403 Forbidden / not persisted):
        var selfReportId = Guid.NewGuid();
        using var selfAttempt = await reporterClient.PostAsJsonAsync("/api/v1/social/safety/reports", new
        {
            reportId = selfReportId,
            reportedResourceId = reporter.Profile,
            reportedResourceType = "social_profile"
        });
        Assert.Equal(HttpStatusCode.Forbidden, selfAttempt.StatusCode);

        // Authorized Social profile report persists under FORCE RLS and is readable ONLY by reporter:
        var validReportId = Guid.NewGuid();
        using var createResponse = await reporterClient.PostAsJsonAsync("/api/v1/social/safety/reports", new
        {
            reportId = validReportId,
            reportedResourceId = reported.Profile,
            reportedResourceType = "social_profile"
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        using var ownerRead = await reporterClient.GetAsync($"/api/v1/social/safety/reports/{validReportId:D}");
        Assert.Equal(HttpStatusCode.OK, ownerRead.StatusCode);
        var ownerJson = await ownerRead.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(validReportId, ownerJson.GetProperty("reportId").GetGuid());
        Assert.Equal(reported.Profile, ownerJson.GetProperty("reportedResourceId").GetGuid());

        // Cross-account read returns 404 (not exposed across profiles under RLS):
        using var bystanderRead = await bystanderClient.GetAsync($"/api/v1/social/safety/reports/{validReportId:D}");
        Assert.Equal(HttpStatusCode.NotFound, bystanderRead.StatusCode);

        // Verify restricted role cannot directly SELECT/INSERT social_moderation_reports:
        await using var verifyDb = store.Database.Open();
        await using var verifyTx = await verifyDb.Database.BeginTransactionAsync();
        await verifyDb.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('role', {store.Role}, true)");
        var noDirectPrivilege = await verifyDb.Database.SqlQueryRaw<bool>("""
            SELECT (NOT has_any_column_privilege('andril_social.social_moderation_reports'::regclass, 'SELECT,INSERT,UPDATE,REFERENCES')
                AND NOT has_table_privilege('andril_social.social_moderation_reports'::regclass, 'DELETE,TRUNCATE')) AS "Value"
            """).SingleAsync();
        Assert.True(noDirectPrivilege);
        await verifyTx.RollbackAsync();
    }

    [LocalPostgresFact]
    public async Task SharedGroups_LearningApplicantReviewAndLifecycleDormancyHolds_WorkUnderForceRls()
    {
        await using var fixture = await SharedGroupsDatabase.CreateAsync();
        var educatorHost = await fixture.SeedAsync("learning");
        var studentApplicant = await fixture.SeedAsync("learning");
        await fixture.GrantEducatorAsync(educatorHost);

        var scope = new GroupModuleScope("learning", GroupKind.Classroom);
        var classroom = await RunGroups(educatorHost, (mgmt, _) =>
            mgmt.CreateAsync(scope, new("Fixed Learning Classroom", null, true, "public"), default));

        var submitted = await RunGroups(studentApplicant, (_, membership) =>
            membership.SubmitJoinRequestStrictAsync(classroom.Id, scope));
        Assert.True(submitted.Success);

        var pending = Assert.Single(await RunGroups(educatorHost, (mgmt, _) =>
            mgmt.ReadPendingAsync(classroom.Id, scope, 10, default)));

        // Prior to 20261202040200_FixLearningApplicantProfileEvidence, DecideAsync failed in read_profile_evidence
        // because profile_is_active queried account_module_lifecycles without learning_eligibility_read_scopes.
        var approved = await RunGroups(educatorHost, (mgmt, _) =>
            mgmt.DecideAsync(classroom.Id, scope, pending.RequestId, true, default));
        Assert.True(approved.Success);
        Assert.True(approved.MembershipCreated);

        var status = await RunGroups(studentApplicant, (mgmt, _) =>
            mgmt.GetOwnStatusAsync(classroom.Id, scope, default));
        Assert.NotNull(status);

        // Unapproved deletion must still fail closed (UnavailableGroupLifecycleTransactionAuthority):
        var lifecycleRepo = new PostgresGroupLifecycleRepository(
            fixture.Options(),
            new UnavailableGroupLifecycleTransactionAuthority(),
            new UnavailableGroupMessageActivityAuthority(),
            deletion: null);
        var decision = await lifecycleRepo.CompleteDeletionAsync(
            new GroupLifecycleScope(classroom.Id, scope),
            Guid.NewGuid(),
            classroom.Revision,
            CancellationToken.None);
        Assert.Equal(GroupLifecycleOutcome.Unavailable, decision.Outcome);

        async Task<T> RunGroups<T>(
            SharedGroupsDatabase.Actor actor,
            Func<GroupManagementService, GroupMembershipOperationService, Task<T>> action)
        {
            await using var accounts = fixture.Database.OpenAccounts();
            var profileService = new SharedGroupsDatabase.FixtureProfileService(
                new PrivateProfileRepository(accounts),
                actor.Account);
            var execution = new GroupsPostgresScope(accounts, fixture.Options(), profileService, actor, fixture.Role);
            var evidence = new PostgresGroupEvidenceProvider(execution);
            var actorContext = new GroupActorContext(profileService, evidence);
            var reader = new PostgresGroupReadRepository(execution);
            var membership = new GroupMembershipOperationService(
                new PostgresGroupMembershipTransactionRepository(execution),
                evidence,
                actorContext);
            var management = new GroupManagementService(
                new PostgresGroupEntryRepository(execution),
                new PostgresGroupHostRequests(execution),
                new GroupDiscoveryAccessService(actorContext, new GroupDiscoveryService(reader)),
                new GroupPersonalParticipationAccessService(actorContext, new GroupPersonalParticipationService(reader)),
                membership);
            return await action(management, membership);
        }
    }

    [LocalPostgresFact]
    public async Task SocialContextualAi_ConsentOfferAllowWithdrawAndFailClosedDispatch_EnforceModuleEpochAndAdultOptIn()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        await MigrateSocialRuntimeAsync(store);
        await SocialMatchingRuntimeCompositionTests.GrantMatchingAsync(store);
        await GrantContextualAiAsync(store);

        var sessionId = Guid.NewGuid();
        var adultActor = await CreateSocialActorAsync(store, adult: true);
        var underageActor = await CreateSocialActorAsync(store, adult: false);

        Guid moduleEpoch;
        await using (var db = store.Database.Open())
        {
            moduleEpoch = await db.Database.SqlQuery<Guid>($"""
                SELECT epoch AS "Value" FROM andril_social_ai.module_epochs WHERE account_id = {adultActor.Account}
                """).SingleAsync();
        }

        var conversationId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var scope = new AiConsentReference(
            new AiOperationReference(new AiAuthorizedActor(adultActor.Account, adultActor.Profile, AiModule.Social),
                conversationId, operationId),
            new AiConsentPurpose(PostgresSocialConsentTransactionAuthority.DefaultPurposeId,
                PostgresSocialConsentTransactionAuthority.DefaultPurposeVersion,
                PostgresSocialConsentTransactionAuthority.DefaultScopeId),
            sessionId, moduleEpoch);
        var fixtureEvidence = new ContextualEvidenceFixture(scope);

        // A normal host, even with contextual AI enabled, lacks the missing production evidence authority.
        using (var unavailableHost = new SocialHttpHost(store, false, false, false, true))
        using (var unavailableClient = ClientFor(unavailableHost, adultActor, sessionId))
        using (var unavailable = await unavailableClient.PostAsJsonAsync("/api/v1/social/ai/contextual/consent/apply", new
        {
            action = "offer", conversationId, operationId, requestId = Guid.NewGuid(),
            sessionEpoch = sessionId, moduleEpoch
        }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, unavailable.StatusCode);
        }

        // Supply an independently established, exact scope in this isolated test host only.
        using var host = new SocialHttpHost(store, false, false, false, true, fixtureEvidence);
        using var adultClient = ClientFor(host, adultActor, sessionId);
        using var underageClient = ClientFor(host, underageActor, Guid.NewGuid());

        using var wrongConversation = await adultClient.PostAsJsonAsync("/api/v1/social/ai/contextual/consent/apply", new
        {
            action = "offer", conversationId = Guid.NewGuid(), operationId, requestId = Guid.NewGuid(),
            sessionEpoch = sessionId, moduleEpoch
        });
        Assert.Equal(HttpStatusCode.Forbidden, wrongConversation.StatusCode);
        using var wrongEpoch = await adultClient.PostAsJsonAsync("/api/v1/social/ai/contextual/consent/apply", new
        {
            action = "offer", conversationId, operationId, requestId = Guid.NewGuid(),
            sessionEpoch = sessionId, moduleEpoch = Guid.NewGuid()
        });
        Assert.Equal(HttpStatusCode.Forbidden, wrongEpoch.StatusCode);

        // Underage Social caller must be rejected (403 Forbidden):
        using var underageOffer = await underageClient.PostAsJsonAsync("/api/v1/social/ai/contextual/consent/apply", new
        {
            action = "offer",
            conversationId = Guid.NewGuid(),
            operationId = Guid.NewGuid(),
            requestId = Guid.NewGuid(),
            sessionEpoch = sessionId,
            moduleEpoch
        });
        Assert.Equal(HttpStatusCode.Forbidden, underageOffer.StatusCode);

        // Adult eligible caller obtains explicit Offer -> Allow -> Withdraw, while evaluate fails closed:
        using var offerResponse = await adultClient.PostAsJsonAsync("/api/v1/social/ai/contextual/consent/apply", new
        {
            action = "offer",
            conversationId,
            operationId,
            requestId = Guid.NewGuid(),
            sessionEpoch = sessionId,
            moduleEpoch
        });
        Assert.Equal(HttpStatusCode.OK, offerResponse.StatusCode);
        var offerPayload = await offerResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Offered", offerPayload.GetProperty("outcome").GetString());
        var offerRevision = offerPayload.GetProperty("revision").GetGuid();

        // A valid-looking client UUID without a server-recorded interaction cannot grant consent.
        using var forgedDecision = await adultClient.PostAsJsonAsync("/api/v1/social/ai/contextual/consent/apply", new
        {
            action = "allow", conversationId, operationId, requestId = Guid.NewGuid(),
            sessionEpoch = sessionId, moduleEpoch, offerRevision, evidenceId = Guid.NewGuid()
        });
        Assert.Equal(HttpStatusCode.OK, forgedDecision.StatusCode);
        var forgedPayload = await forgedDecision.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Denied", forgedPayload.GetProperty("outcome").GetString());
        var evidenceId = fixtureEvidence.RecordAllow(offerRevision);

        using var allowResponse = await adultClient.PostAsJsonAsync("/api/v1/social/ai/contextual/consent/apply", new
        {
            action = "allow",
            conversationId,
            operationId,
            requestId = Guid.NewGuid(),
            sessionEpoch = sessionId,
            moduleEpoch,
            offerRevision,
            evidenceId
        });
        Assert.Equal(HttpStatusCode.OK, allowResponse.StatusCode);
        var allowPayload = await allowResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("DecisionRecorded", allowPayload.GetProperty("outcome").GetString());
        Assert.Equal("GrantedUnused", allowPayload.GetProperty("state").GetString());
        var grantedRevision = allowPayload.GetProperty("revision").GetGuid();

        using var statusResponse = await adultClient.PostAsJsonAsync("/api/v1/social/ai/contextual/consent/status", new
        {
            conversationId,
            operationId,
            sessionEpoch = sessionId,
            moduleEpoch
        });
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        var statusPayload = await statusResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("GrantedUnused", statusPayload.GetProperty("state").GetString());

        // Evaluate endpoint must fail closed (never fake LLM reply) when dispatch/privacy grant is absent:
        using var evaluateResponse = await adultClient.PostAsJsonAsync("/api/v1/social/ai/contextual/recommendations/evaluate", new
        {
            conversationId,
            operationId,
            sessionEpoch = sessionId,
            moduleEpoch,
            consentRevision = grantedRevision,
            attemptId = Guid.NewGuid()
        });
        Assert.True(
            evaluateResponse.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.Forbidden,
            $"Unexpected status {evaluateResponse.StatusCode}");

        // Withdraw consent cleanly:
        using var withdrawResponse = await adultClient.PostAsJsonAsync("/api/v1/social/ai/contextual/consent/apply", new
        {
            action = "withdraw",
            conversationId,
            operationId,
            requestId = Guid.NewGuid(),
            sessionEpoch = sessionId,
            moduleEpoch
        });
        Assert.Equal(HttpStatusCode.OK, withdrawResponse.StatusCode);
        var withdrawPayload = await withdrawResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Withdrawn", withdrawPayload.GetProperty("outcome").GetString());
        Assert.Equal("Revoked", withdrawPayload.GetProperty("state").GetString());
    }

    private static async Task<SocialLifecycleDatabase.Actor> CreateSocialActorAsync(SocialLifecycleDatabase store, bool adult)
    {
        var actor = await QuestionnaireHarness.SeedAsync(store, active: true, minor: !adult, module: "social");
        await using var db = store.Database.OpenAccounts();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_identity.account_demographics SET gender = 'female' WHERE account_id = {actor.Account};
            UPDATE andril_identity.private_module_profiles SET display_name = {"Social-" + actor.Profile.ToString("N")[..8]} WHERE id = {actor.Profile};
            """);
        return actor;
    }

    private static async Task SetMatchingPreferencesAndLocationAsync(HttpClient client)
    {
        using var pref = await client.PutAsJsonAsync("/api/v1/social/matching/preferences", new
        {
            discoverable = true,
            minAge = 18,
            maxAge = 45,
            minDistanceKm = 0,
            maxDistanceKm = 50,
            showMe = "All",
            languages = new[] { "Tamil" },
            connectionGoals = new[] { "Friendship" }
        });
        Assert.Equal(HttpStatusCode.NoContent, pref.StatusCode);

        using var loc = await client.PutAsJsonAsync("/api/v1/social/location", new
        {
            latitude = 6.927100m,
            longitude = 79.861200m,
            consent = true
        });
        Assert.Equal(HttpStatusCode.NoContent, loc.StatusCode);
    }

    private static async Task MigrateSocialRuntimeAsync(SocialLifecycleDatabase store)
    {
        // Social session invalidation depends on the canonical M2 authority chain.
        await using (var economyPrerequisite = new EconomyDbContext(new DbContextOptionsBuilder<EconomyDbContext>()
            .UseNpgsql(store.Database.ConnectionString, p => p.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy")).Options))
            await economyPrerequisite.Database.MigrateAsync();
        await using (var authorityPrerequisite = new FinancialAuthorityDbContext(new DbContextOptionsBuilder<FinancialAuthorityDbContext>()
            .UseNpgsql(store.Database.ConnectionString, p => p.MigrationsHistoryTable(FinancialAuthorityDbContext.History, FinancialAuthorityDbContext.Schema)).Options))
            await authorityPrerequisite.Database.MigrateAsync();

        var options = new DbContextOptionsBuilder<SocialRuntimeDbContext>()
            .UseNpgsql(store.Database.ConnectionString)
            .Options;
        await using var runtimeDb = new SocialRuntimeDbContext(options);
        await runtimeDb.Database.MigrateAsync();
    }

    private static async Task GrantExplicitEligibilityAsync(SocialLifecycleDatabase store)
    {
        await using var db = store.Database.Open();
        using var cmd = new NpgsqlCommandBuilder();
        var role = cmd.QuoteIdentifier(store.Role);
        await db.Database.ExecuteSqlRawAsync($"""
            GRANT EXECUTE ON FUNCTION andril_social.read_social_matching_eligibility(uuid, uuid, integer) TO {role};
            """);
    }

    private static async Task GrantAbuseReportingAsync(SocialLifecycleDatabase store)
    {
        await using var db = store.Database.Open();
        using var cmd = new NpgsqlCommandBuilder();
        var role = cmd.QuoteIdentifier(store.Role);
        await db.Database.ExecuteSqlRawAsync($"""
            GRANT EXECUTE ON FUNCTION
                andril_social.can_submit_social_abuse_report(uuid, uuid, text),
                andril_social.submit_social_abuse_report(uuid, uuid, uuid, uuid, text, timestamp with time zone),
                andril_social.read_social_abuse_report(uuid, uuid) TO {role};
            """);
    }

    private static async Task GrantContextualAiAsync(SocialLifecycleDatabase store)
    {
        await using var db = store.Database.Open();
        using var cmd = new NpgsqlCommandBuilder();
        var role = cmd.QuoteIdentifier(store.Role);
        await db.Database.ExecuteSqlRawAsync($"""
            GRANT USAGE ON SCHEMA andril_social_ai TO {role};
            GRANT EXECUTE ON FUNCTION
                andril_social_ai.read_social_contextual_actor_state(uuid),
                andril_social_ai.is_current_module_epoch(uuid, uuid, uuid) TO {role};
            """);
    }

    private static async Task GrantPersonalityAsync(SocialLifecycleDatabase store)
    {
        await using var db = store.Database.Open();
        using var cmd = new NpgsqlCommandBuilder();
        var role = cmd.QuoteIdentifier(store.Role);
        await db.Database.ExecuteSqlRawAsync($"""
            GRANT EXECUTE ON FUNCTION
                andril_social.read_social_matching_personality(uuid, uuid, integer),
                andril_social.set_social_archetype_confirmation(uuid, uuid, integer, integer, integer),
                andril_social.set_social_personality_preferences(uuid, text, text, text) TO {role};
            """);
    }

    private static HttpClient ClientFor(WebApplicationFactory<Program> factory, SocialLifecycleDatabase.Actor actor, Guid? sessionId = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var sid = sessionId ?? Guid.NewGuid();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            $"confirmed-{actor.Subject}:{sid:D}");
        return client;
    }

    private sealed class TestCurrentUser(Guid subject) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => subject;
        public string? Email => null;
    }

    private sealed class SocialHttpHost(
        SocialLifecycleDatabase database,
        bool explicitEligibility,
        bool personality,
        bool abuseReporting,
        bool contextualAi,
        ISocialConsentRuntimeEvidence? fixtureEvidence = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var settings = SocialMatchingRuntimeCompositionTests.Settings(database);
            settings["SocialMatching:EnablePersistence"] = "true";
            settings["SocialMatching:EnableDistanceDiscovery"] = "true";
            settings["SocialMatching:EnableExplicitEligibilityProjection"] = explicitEligibility.ToString();
            settings["SocialMatching:EnablePersonality"] = personality.ToString();
            settings["SocialMatching:EnableAbuseReporting"] = abuseReporting.ToString();
            settings["Social:ContextualAi:Enabled"] = contextualAi.ToString();
            settings["SocialQuestionnaire:RuntimeRole"] = database.Role;
            foreach (var (name, version) in new[] { ("Terms", "fixture-terms-v1"), ("Privacy", "fixture-privacy-v1"), ("CommunityGuidelines", "fixture-community-v1") })
            {
                settings[$"AccountPolicies:{name}:Version"] = version;
                settings[$"AccountPolicies:{name}:Language"] = "en";
                settings[$"AccountPolicies:{name}:Url"] = $"https://example.invalid/{name}";
            }
            DisposableHttpHostConfiguration.PreferDisposableConfiguration(builder, settings);
            builder.UseEnvironment(DisposableHttpHostConfiguration.DefaultHostEnvironment);
            builder.ConfigureTestServices(services =>
            {
                const string scheme = "MatchingFixture";
                services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, SessionAwareFixtureAuth>(scheme, _ => { });
                DisposableHttpHostConfiguration.ConfigureFixtureAuthenticationDefaults(services, scheme);
                services.RemoveAll<ISupabaseUserVerifier>();
                services.AddSingleton<ISupabaseUserVerifier, SessionAwareUserVerifier>();
                services.AddSingleton<IStartupFilter, QuestionnaireHarness.Loopback>();
                if (fixtureEvidence is not null)
                    services.AddSingleton<ISocialConsentRuntimeEvidence>(fixtureEvidence);
                DisposableHttpHostConfiguration.RegisterConfirmedIdentityHttpFixtures(services);
            });
        }
    }

    // Synthetic, exact-scope interaction authority for this HTTP/relational test only.
    // Production never registers this fixture; no claim of durable production evidence is made.
    private sealed class ContextualEvidenceFixture(AiConsentReference scope) : ISocialConsentRuntimeEvidence
    {
        private AiConsentDecisionRequest? _recorded;
        public Guid RecordAllow(Guid offerRevision)
        {
            var id = Guid.NewGuid();
            _recorded = new AiConsentDecisionRequest(scope, Guid.NewGuid(), offerRevision, AiConsentDecision.Allow, id);
            return id;
        }

        public Task<bool> VerifyLiveScopeAsync(SocialDbContext database, AiOperationReference operation,
            Guid sessionEpoch, Guid moduleEpoch, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(database.Database.CurrentTransaction is not null &&
                operation == scope.Operation && sessionEpoch == scope.SessionEpoch && moduleEpoch == scope.ModuleEpoch);
        }

        public Task<bool> VerifyExplicitRequestAsync(SocialDbContext database, AiConsentOfferRequest request,
            CancellationToken token) => Task.FromResult(false);

        public Task<bool> VerifyDecisionAsync(SocialDbContext database, AiConsentDecisionRequest request,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(database.Database.CurrentTransaction is not null &&
                _recorded is { } recorded && request.Reference == recorded.Reference &&
                request.OfferRevision == recorded.OfferRevision && request.Decision == recorded.Decision &&
                request.DecisionEvidenceId == recorded.DecisionEvidenceId);
        }

        public Task<bool> FencePendingAsync(SocialDbContext database, AiConsentReference reference,
            Guid attemptId, CancellationToken token) => Task.FromResult(false);

        public Task<bool> VerifySystemEventAsync(SocialDbContext database, AiConsentSystemInvalidation evidence,
            CancellationToken token) => Task.FromResult(false);
    }

    private sealed class SessionAwareUserVerifier : ISupabaseUserVerifier
    {
        public Task<SupabaseUserVerification> VerifyAsync(Guid subject, string accessToken, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(
                accessToken.StartsWith($"confirmed-{subject}:", StringComparison.Ordinal)
                    ? SupabaseUserVerification.Confirmed
                    : SupabaseUserVerification.Unauthorized);
        }
    }

    private sealed class SessionAwareFixtureAuth(
        Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer confirmed-", StringComparison.Ordinal))
                return Task.FromResult(AuthenticateResult.NoResult());
            var payload = header["Bearer confirmed-".Length..].Trim();
            var parts = payload.Split(':', 2);
            if (parts.Length != 2 || !Guid.TryParse(parts[0], out var sub) || !Guid.TryParse(parts[1], out var sid))
                return Task.FromResult(AuthenticateResult.Fail("Invalid fixture bearer token."));
            var claims = new[]
            {
                new System.Security.Claims.Claim("sub", sub.ToString("D")),
                new System.Security.Claims.Claim("role", "authenticated"),
                new System.Security.Claims.Claim("is_anonymous", "false"),
                new System.Security.Claims.Claim("session_id", sid.ToString("D"))
            };
            var principal = new System.Security.Claims.ClaimsPrincipal(
                new System.Security.Claims.ClaimsIdentity(claims, "MatchingFixture"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "MatchingFixture")));
        }
    }
}
