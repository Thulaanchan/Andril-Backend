using System.Net;
using System.Security.Claims;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.API.Authorization.Learning;
using Andril.API.Extensions;
using Andril.AI.Interfaces;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Andril.SecurityTests.Authorization.Admin;

public sealed class WorkstreamBAdminAndSafetySecurityTests
{
    [Fact]
    public async Task LearningCatalogueCurationAuthority_RequiresApprovalGrantMfaAndPostAwaitRevalidation()
    {
        var subject = Guid.NewGuid();
        var current = new StubCurrentUser(subject);
        var identity = new StubOnboardingIdentity(subject);
        var reader = new MutableAdminReader(subject, "learning.catalogue.publish", AdminModuleScope.Learning);
        var mfa = new MutableMfaReader(subject);

        var authority = new AdminPermissionBackedLearningCatalogueCurationAuthority(
            current,
            identity,
            reader,
            "learning.catalogue.publish",
            mfa);

        var categoryId = Guid.NewGuid();
        var validPub = new LearningCataloguePublication(
            Guid.NewGuid(),
            "PROD-CAT-2026-01",
            [new LearningCatalogueCategory(categoryId, "Languages")],
            [new LearningCatalogueSkill(Guid.NewGuid(), categoryId, "Japanese", true, LearningSkillCatalogueStatus.Active)]);

        // Empty approval reference fails closed:
        Assert.Throws<ArgumentException>(() => new LearningCataloguePublication(
            Guid.NewGuid(),
            "",
            [new LearningCatalogueCategory(categoryId, "Languages")],
            [new LearningCatalogueSkill(Guid.NewGuid(), categoryId, "Japanese", true, LearningSkillCatalogueStatus.Active)]));

        var executed = 0;
        // A granted permission alone must never bypass a missing MFA authority.
        var noMfaAuthority = new AdminPermissionBackedLearningCatalogueCurationAuthority(
            current, identity, reader, "learning.catalogue.publish");
        Assert.Equal(LearningCatalogueOutcome.Denied, await noMfaAuthority.WithAuthorizedPublicationAsync(
            Guid.NewGuid(), validPub, _ => { executed++; return Task.FromResult(LearningCatalogueOutcome.Available); }));
        Assert.Equal(0, executed);

        // Missing MFA denies without invoking callback:
        mfa.Allow = false;
        Assert.Equal(LearningCatalogueOutcome.Denied, await authority.WithAuthorizedPublicationAsync(
            Guid.NewGuid(), validPub, _ => { executed++; return Task.FromResult(LearningCatalogueOutcome.Available); }));
        Assert.Equal(0, executed);

        // Revoked grant during post-authorization revalidation denies before callback commit:
        mfa.Allow = true;
        reader.OnCheck = callCount => { if (callCount == 2) reader.Allow = false; };
        Assert.Equal(LearningCatalogueOutcome.Denied, await authority.WithAuthorizedPublicationAsync(
            Guid.NewGuid(), validPub, _ => { executed++; return Task.FromResult(LearningCatalogueOutcome.Available); }));
        Assert.Equal(0, executed);

        // Active grant + MFA succeeds cleanly once:
        reader.OnCheck = null;
        reader.Allow = true;
        Assert.Equal(LearningCatalogueOutcome.Available, await authority.WithAuthorizedPublicationAsync(
            Guid.NewGuid(), validPub, _ => { executed++; return Task.FromResult(LearningCatalogueOutcome.Available); }));
        Assert.Equal(1, executed);
    }

    [Fact]
    public async Task DefaultHost_DisablesAdminAiSafetyAndKeepsModerationRoutesProtectedWhenEnabled()
    {
        var emptyConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var defaultServices = new ServiceCollection();
        defaultServices.AddVerifiedAdminAiSafetyRuntime(emptyConfig);
        Assert.DoesNotContain(defaultServices, sd => sd.ServiceType == typeof(IAiSafetyReviewGateway));

        var missingConnConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AiSafety:AdminReview:Enabled"] = "true"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedAdminAiSafetyRuntime(missingConnConfig));

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AndrilAccounts"] = "Host=127.0.0.1;Port=5432;Database=unused;Username=nobody;Password=nobody",
            ["Moderation:Cases:Enabled"] = "true",
            ["AiSafety:AdminReview:Enabled"] = "true"
        });
        builder.Services.AddProblemDetails();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddAuthorization();
        builder.Services.AddSupabaseAuthentication(builder.Configuration, isDevelopment: true);
        builder.Services.AddAccounts(builder.Configuration);
        builder.Services.AddSupabaseIdentityVerification(builder.Configuration, isDevelopment: true);
        builder.Services.AddModerationCaseAuthority();
        builder.Services.AddVerifiedModerationCaseRuntime(builder.Configuration);
        builder.Services.AddVerifiedAdminAiSafetyRuntime(builder.Configuration, isDevelopment: true);

        await using var app = builder.Build();
        app.MapVerifiedModerationCaseRuntime();
        app.MapVerifiedAdminAiSafetyRuntime();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .ToArray();

        var caseEndpoints = endpoints
            .Where(e => (e.RoutePattern.RawText ?? string.Empty).StartsWith("/api/v1/moderation/cases", StringComparison.Ordinal))
            .ToArray();
        Assert.True(caseEndpoints.Length >= 5);
        Assert.All(caseEndpoints, e => Assert.NotNull(e.Metadata.GetMetadata<ConfirmedIdentityRequired>()));

        var aiSafetyEndpoints = endpoints
            .Where(e => (e.RoutePattern.RawText ?? string.Empty).StartsWith("/api/v1/admin/ai-safety", StringComparison.Ordinal))
            .ToArray();
        Assert.Single(aiSafetyEndpoints);
        Assert.NotNull(aiSafetyEndpoints[0].Metadata.GetMetadata<ConfirmedIdentityRequired>());
    }

    private sealed class StubCurrentUser(Guid subject) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => subject;
        public string? Email => "curator@andril.example";
        public string? Role => "authenticated";
    }

    private sealed class StubOnboardingIdentity(Guid subject) : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid target) => target == subject;
    }

    private sealed class MutableMfaReader(Guid subject) : IAdminCurrentMfaEvidenceReader
    {
        public bool Allow { get; set; } = true;
        public Task<bool> HasCurrentMfaAsync(Guid verifiedSubject, CancellationToken cancellationToken = default) =>
            Task.FromResult(Allow && verifiedSubject == subject);
    }

    private sealed class MutableAdminReader(Guid expectedSubject, string expectedPermission, string expectedScope) : IAdminPermissionReader
    {
        private int _calls;
        public bool Allow { get; set; } = true;
        public Action<int>? OnCheck { get; set; }

        public Task<bool> HasPermissionAsync(string verifiedSubject, string permission, string? moduleScope, CancellationToken cancellationToken = default)
        {
            OnCheck?.Invoke(++_calls);
            return Task.FromResult(
                Allow &&
                verifiedSubject == expectedSubject.ToString("D") &&
                permission == expectedPermission &&
                moduleScope == expectedScope);
        }
    }
}
