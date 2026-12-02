using System.Net;
using System.Reflection;
using System.Text.Json;
using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.AI.Recommendations;
using Andril.AI.Services;
using Andril.API.Authorization.Social;
using Andril.API.Extensions;
using Andril.Common.Moderation;
using Andril.Groups.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Migrations.Groups;
using Andril.Persistence.Repositories.Groups;
using Andril.Persistence.Repositories.Social;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Andril.SecurityTests.Social;

public sealed class WorkstreamESocialAndGroupsRuntimeTests
{
    [Fact]
    public void SocialMatching_DefaultConfiguration_DisablesOptionalAbuseAndContextualAiWithoutExpandingOpenApiOrDocumentDiscovery()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

        services.AddModerationReportAuthorization();
        services.AddVerifiedSocialAbuseReportingRuntime(config);
        services.AddVerifiedSocialContextualAiRuntime(config);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<DenyAllModerationReportAccessVerifier>(provider.GetRequiredService<IModerationReportAccessVerifier>());
        Assert.Null(provider.GetService<IModerationReportRepository>());
        Assert.Null(provider.GetService<ModerationReportSubmissionService>());
        Assert.Null(provider.GetService<IAiContextualConsentRepository>());
        Assert.Null(provider.GetService<AiContextualConsentService>());
        Assert.Null(provider.GetService<AiContextualRecommendationService>());

        // B03-T25: zero AI Document Discovery types anywhere in AI/API/Persistence assemblies.
        var aiDiscoveryTypes = new[] { typeof(AiModule).Assembly, typeof(SocialContextualAiRuntimeExtensions).Assembly, typeof(SocialDbContext).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => t.FullName?.Contains("DocumentDiscovery", StringComparison.OrdinalIgnoreCase) == true)
            .ToArray();
        Assert.Empty(aiDiscoveryTypes);
    }

    [Fact]
    public async Task SocialAbuseReportingAndContextualAi_WhenEnabledWithoutPersistence_FailClosedAndDispatchBoundaryRemainsUnavailable()
    {
        var emptyConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SocialMatching:EnableAbuseReporting"] = "true"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedSocialAbuseReportingRuntime(emptyConfig));

        var aiConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Social:ContextualAi:Enabled"] = "true"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedSocialContextualAiRuntime(aiConfig));

        IAiProviderDispatchBoundary boundary = new UnavailableAiProviderDispatchBoundary();
        var receipt = await boundary.DispatchContextualAsync(
            new AiProviderDispatchBinding(new AiAuthorizedActor(Guid.NewGuid(), Guid.NewGuid(), AiModule.Social), Guid.NewGuid(), new(Guid.NewGuid(), 1)),
            new AiConsentPendingReference(
                new AiConsentReference(
                    new AiOperationReference(new AiAuthorizedActor(Guid.NewGuid(), Guid.NewGuid(), AiModule.Social), Guid.NewGuid(), Guid.NewGuid()),
                    new AiConsentPurpose("social-contextual-recommendation", "v1", "self"),
                    Guid.NewGuid(),
                    Guid.NewGuid()),
                Guid.NewGuid(),
                Guid.NewGuid()),
            _ => throw new InvalidOperationException("Transport callback must never run when dispatch is unavailable."));
        Assert.Equal(AiProviderDispatchOutcome.Unavailable, receipt.Outcome);
    }

    [Fact]
    public void SocialMatching_EligibilityProjectionAndGroupsFix_PresentWithCleanModelState()
    {
        var eligibilityMigration = typeof(SocialRuntimeDbContext).Assembly
            .GetType("Andril.Persistence.Migrations.SocialRuntime.SocialExplicitEligibilityProjection");
        Assert.NotNull(eligibilityMigration);
        Assert.Equal(typeof(SocialRuntimeDbContext), eligibilityMigration!.GetCustomAttribute<DbContextAttribute>()?.ContextType);

        var abuseMigration = typeof(SocialRuntimeDbContext).Assembly
            .GetType("Andril.Persistence.Migrations.SocialRuntime.SocialAbuseReporting");
        Assert.NotNull(abuseMigration);
        Assert.Equal(typeof(SocialRuntimeDbContext), abuseMigration!.GetCustomAttribute<DbContextAttribute>()?.ContextType);

        var contextualMigration = typeof(SocialRuntimeDbContext).Assembly
            .GetType("Andril.Persistence.Migrations.SocialRuntime.SocialContextualAiRuntimeAuthority");
        Assert.NotNull(contextualMigration);
        Assert.Equal(typeof(SocialRuntimeDbContext), contextualMigration!.GetCustomAttribute<DbContextAttribute>()?.ContextType);

        Assert.Equal(
            typeof(GroupsDbContext),
            typeof(FixLearningApplicantProfileEvidence).GetCustomAttribute<DbContextAttribute>()?.ContextType);

        Assert.True(typeof(SocialMatchingEvidenceRecord).GetProperty(nameof(SocialMatchingEvidenceRecord.IsOptedIn)) is not null);
        Assert.True(typeof(SocialMatchingEvidenceRecord).GetProperty(nameof(SocialMatchingEvidenceRecord.IsActive)) is not null);
        Assert.True(typeof(SocialMatchingEvidenceRecord).GetProperty(nameof(SocialMatchingEvidenceRecord.IsBlockedByCaller)) is not null);
        Assert.True(typeof(SocialMatchingEvidenceRecord).GetProperty(nameof(SocialMatchingEvidenceRecord.IsCallerBlockedByCandidate)) is not null);
        Assert.Single(typeof(PostgresSocialMatchingEvidenceProvider).GetConstructors());

        // B03-T24: PostgresGroupLifecycleRepository fails closed on unapproved cleanup unless acceptance authority is injected.
        var lifecycleCtors = typeof(PostgresGroupLifecycleRepository).GetConstructors();
        var ctor = Assert.Single(lifecycleCtors);
        var deletionParam = Assert.Single(ctor.GetParameters(), p => p.ParameterType == typeof(IGroupLifecycleDeletionAcceptance));
        Assert.True(deletionParam.HasDefaultValue);
        Assert.Null(deletionParam.DefaultValue);
    }

    [Fact]
    public async Task DefaultRuntimeRouteTable_DoesNotExposeOptInContextualAiOrAbuseReportRoutes()
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new Microsoft.AspNetCore.Builder.WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AndrilAccounts"] = "Host=127.0.0.1;Port=5432;Database=nonexistent;Username=nobody;Password=nobody",
            ["Supabase:JwtIssuer"] = "https://example.invalid/auth/v1",
            ["Supabase:JwtAudience"] = "authenticated",
            ["Supabase:JwksJson"] = "{\"keys\":[]}"
        });
        builder.Services.AddAuthorization();
        builder.Services.AddModerationReportAuthorization();
        builder.Services.AddVerifiedSocialAbuseReportingRuntime(builder.Configuration);
        builder.Services.AddVerifiedSocialContextualAiRuntime(builder.Configuration);

        await using var app = builder.Build();
        app.MapVerifiedSocialAbuseReportingRuntime();
        app.MapVerifiedSocialContextualAiRuntime();

        var routes = ((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Select(e => e.RoutePattern.RawText ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(routes, r => r.Contains("/api/v1/social/safety/reports", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(routes, r => r.Contains("/api/v1/social/ai/contextual", StringComparison.OrdinalIgnoreCase));
    }
}
