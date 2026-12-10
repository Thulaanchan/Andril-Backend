using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.API.Extensions;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Moderation;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Andril.SecurityTests.Moderation;

public sealed class ModerationCaseAuthorizationSecurityTests
{
    private static readonly Guid ActorId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid ReporterId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid ResourceId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid ReportId = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid CaseId = Guid.Parse("55555555-5555-4555-8555-555555555555");
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 1, 11, 0, 0, TimeSpan.Zero);

    private static ModerationReport CreateReport(string moduleScope = "learning") =>
        new(ReportId, ReporterId, ResourceId, "note", moduleScope, FixedUtc);

    private static ModerationCase CreateCase(string moduleScope = "learning") =>
        new(CaseId, ReportId, moduleScope, FixedUtc);

    [Fact]
    public async Task AddModerationCaseAuthority_RegistersDenyAllDefaults()
    {
        var services = new ServiceCollection();
        services.AddModerationCaseAuthority();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var reviewerAuthority = Assert.Single(scope.ServiceProvider.GetServices<IModerationCaseReviewerAuthority>());
        var caseRepository = Assert.Single(scope.ServiceProvider.GetServices<IModerationCaseRepository>());
        var evidenceReader = Assert.Single(scope.ServiceProvider.GetServices<IModerationCaseEvidenceReader>());
        var auditWriter = Assert.Single(scope.ServiceProvider.GetServices<IModerationCaseAuditWriter>());

        Assert.IsType<DenyAllModerationCaseReviewerAuthority>(reviewerAuthority);
        Assert.IsType<DenyAllModerationCaseRepository>(caseRepository);
        Assert.IsType<DenyAllModerationCaseEvidenceReader>(evidenceReader);
        Assert.IsType<DenyAllModerationCaseAuditWriter>(auditWriter);

        var auth = await reviewerAuthority.AuthorizeReviewerAsync(
            ActorId,
            CreateCase(),
            ModerationCaseAction.InspectEvidence);

        Assert.False(auth.IsAuthorized);
        Assert.Equal(Guid.Empty, auth.ReviewerGrantRevision);
    }

    [Fact]
    public void AddModerationCaseAuthority_RequiresExplicitReportRepository()
    {
        var services = new ServiceCollection();
        services.AddModerationCaseAuthority();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.Null(scope.ServiceProvider.GetService<IModerationReportRepository>());
        Assert.Throws<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<ModerationCaseCoordinationService>());
    }

    [Fact]
    public void AddModerationCaseAuthority_DeduplicatesRepeatedRegistrations_AndPreservesCustomProviders()
    {
        var services = new ServiceCollection();
        var customAuthority = new CustomReviewerAuthority();
        services.AddScoped<IModerationCaseReviewerAuthority>(_ => customAuthority);

        services.AddModerationCaseAuthority();
        services.AddModerationCaseAuthority();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var resolvedAuthority = Assert.Single(scope.ServiceProvider.GetServices<IModerationCaseReviewerAuthority>());
        Assert.Same(customAuthority, resolvedAuthority);
        Assert.Single(scope.ServiceProvider.GetServices<IModerationCaseRepository>());
        Assert.Single(scope.ServiceProvider.GetServices<IModerationCaseEvidenceReader>());
        Assert.Single(scope.ServiceProvider.GetServices<IModerationCaseAuditWriter>());
    }

    [Fact]
    public async Task OrdinaryAdminPermissionGrants_NeverAuthorizeModerationCaseActions()
    {
        var services = new ServiceCollection();
        services.AddDenyAllAdminAuthorization();
        services.AddAdminModuleAuthorization();
        services.AddScoped<IAdminPermissionReader, AllowAllAdminPermissionReader>();

        var reportRepository = new StoredReportRepository(CreateReport("learning"));
        var caseRepository = new StoredCaseRepository(CreateCase("learning"));
        var evidenceReader = new StubEvidenceReader();
        var auditWriter = new StubAuditWriter();

        services.AddScoped<IModerationReportRepository>(_ => reportRepository);
        services.AddScoped<IModerationCaseRepository>(_ => caseRepository);
        services.AddScoped<IModerationCaseEvidenceReader>(_ => evidenceReader);
        services.AddScoped<IModerationCaseAuditWriter>(_ => auditWriter);
        services.AddModerationCaseAuthority();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var adminReader = scope.ServiceProvider.GetRequiredService<IAdminPermissionReader>();
        Assert.True(await adminReader.HasPermissionAsync(ActorId.ToString("D"), "moderation:inspect", "learning"));

        var reviewerAuthority = scope.ServiceProvider.GetRequiredService<IModerationCaseReviewerAuthority>();
        Assert.IsType<DenyAllModerationCaseReviewerAuthority>(reviewerAuthority);

        var coordination = scope.ServiceProvider.GetRequiredService<ModerationCaseCoordinationService>();

        var openResult = await coordination.OpenBoundCaseAsync(ActorId, CreateReport("learning"), CreateCase("learning"));
        var assignResult = await coordination.AssignReviewerAsync(ActorId, CaseId, "learning", ActorId, 1, 1);
        var evidenceResult = await coordination.InspectEvidenceAsync(ActorId, CaseId, "learning", 1);
        var decisionResult = await coordination.RecordDecisionAsync(
            ActorId,
            CaseId,
            "learning",
            Guid.NewGuid(),
            ModerationCaseDecisionKind.NoViolation,
            1,
            1,
            1);

        Assert.Equal(ModerationCaseOutcome.ReviewerUnauthorized, openResult.Outcome);
        Assert.Equal(ModerationCaseOutcome.ReviewerUnauthorized, assignResult.Outcome);
        Assert.Equal(ModerationCaseOutcome.ReviewerUnauthorized, evidenceResult.Outcome);
        Assert.Equal(ModerationCaseOutcome.ReviewerUnauthorized, decisionResult.Outcome);
        Assert.Null(evidenceResult.Value);
        Assert.Empty(auditWriter.Entries);
    }

    [Fact]
    public void ActualApiHost_DoesNotImplicitlyActivateModerationCaseAuthority()
    {
        using var factory = new ModerationSecurityHostFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();

        Assert.Null(scope.ServiceProvider.GetService<IModerationCaseReviewerAuthority>());
        Assert.Null(scope.ServiceProvider.GetService<ModerationCaseCoordinationService>());
    }

    [Fact]
    public async Task DecisionEndpoint_IncludesModuleScopeInReceipt_AndFailsClosedOnMidFlightMfaRevocation()
    {
        var subject = Guid.NewGuid();
        var accountRepo = new DecisionStubAccountRepo(subject);
        var account = (await accountRepo.FindBySubjectAsync(subject))!;
        var mfaCalls = 0;
        var revokeMidFlight = false;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AndrilAccounts"] = "Host=127.0.0.1;Port=5432;Database=unused;Username=nobody;Password=nobody",
            ["Moderation:Cases:Enabled"] = "true"
        });
        builder.Services.AddProblemDetails();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddAuthentication("Test")
            .AddScheme<AuthenticationSchemeOptions, DecisionTestAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddModerationCaseAuthority();
        builder.Services.AddVerifiedModerationCaseRuntime(builder.Configuration);
        builder.Services.Replace(ServiceDescriptor.Scoped<ICurrentUser>(_ => new DecisionStubCurrentUser(subject)));
        builder.Services.Replace(ServiceDescriptor.Scoped<IOnboardingIdentity>(_ => new DecisionStubOnboardingIdentity(subject)));
        builder.Services.Replace(ServiceDescriptor.Scoped<IAccountRepository>(_ => accountRepo));
        builder.Services.Replace(ServiceDescriptor.Scoped<IAdminCurrentMfaEvidenceReader>(_ =>
            new DelegateDecisionMfaReader(() =>
            {
                mfaCalls++;
                return !(revokeMidFlight && mfaCalls % 2 == 0);
            })));
        builder.Services.Replace(ServiceDescriptor.Scoped<IModerationReportRepository>(_ =>
            new StoredReportRepository(CreateReport("learning"))));
        builder.Services.Replace(ServiceDescriptor.Scoped<IModerationCaseReviewerAuthority>(_ =>
            new AllowReviewerAuthority()));
        var caseRepo = new DecisionCapableCaseRepository(CreateCase("learning"), account.Id);
        builder.Services.Replace(ServiceDescriptor.Scoped<IModerationCaseRepository>(_ => caseRepo));
        builder.Services.Replace(ServiceDescriptor.Scoped<IModerationCaseEvidenceReader>(_ =>
            new StubEvidenceReader()));
        builder.Services.Replace(ServiceDescriptor.Scoped<IModerationCaseAuditWriter>(_ =>
            new StubAuditWriter()));

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedModerationCaseRuntime();
        await app.StartAsync();

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test", subject.ToString("D"));

        var validResponse = await client.PostAsJsonAsync(
            $"/api/v1/moderation/cases/{CaseId:D}/decisions",
            new
            {
                moduleScope = "learning",
                decisionId = Guid.NewGuid(),
                decisionKind = ModerationCaseDecisionKind.NoViolation,
                expectedCaseRevision = 1L,
                expectedAssignmentRevision = 1L,
                expectedEvidenceRevision = 1L
            });
        Assert.Equal(HttpStatusCode.OK, validResponse.StatusCode);
        Assert.Equal(1, caseRepo.TryRecordDecisionCalls);
        using var receipt = JsonDocument.Parse(await validResponse.Content.ReadAsStringAsync());
        Assert.Equal(CaseId.ToString("D"), receipt.RootElement.GetProperty("caseId").GetString());
        Assert.Equal("learning", receipt.RootElement.GetProperty("moduleScope").GetString());
        Assert.Equal("Decided", receipt.RootElement.GetProperty("state").GetString());
        Assert.Equal(2L, receipt.RootElement.GetProperty("caseRevision").GetInt64());
        Assert.Equal("NoViolation", receipt.RootElement.GetProperty("decisionKind").GetString());

        revokeMidFlight = true;
        mfaCalls = 0;
        var revokedResponse = await client.PostAsJsonAsync(
            $"/api/v1/moderation/cases/{CaseId:D}/decisions",
            new
            {
                moduleScope = "learning",
                decisionId = Guid.NewGuid(),
                decisionKind = ModerationCaseDecisionKind.NoViolation,
                expectedCaseRevision = 1L,
                expectedAssignmentRevision = 1L,
                expectedEvidenceRevision = 1L
            });
        Assert.Equal(HttpStatusCode.Forbidden, revokedResponse.StatusCode);
        Assert.Equal(1, caseRepo.TryRecordDecisionCalls);
    }

    private sealed class ModerationSecurityHostFactory : WebApplicationFactory<Program>
    {
        public ModerationSecurityHostFactory()
        {
            ClientOptions.BaseAddress = new Uri("https://localhost");
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["SupabaseAuth:ProjectUrl"] = "https://andril-test.supabase.co",
                    ["SupabaseAuth:SigningAlgorithm"] = "ES256",
                    ["SupabaseAuth:Audience"] = "authenticated",
                    ["SupabaseIdentity:PublishableKey"] = "sb_publishable_synthetic_test_fixture"
                });
            });
        }
    }

    private sealed class AllowAllAdminPermissionReader : IAdminPermissionReader
    {
        public Task<bool> HasPermissionAsync(
            string verifiedSubject,
            string permission,
            string? moduleScope,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class CustomReviewerAuthority : IModerationCaseReviewerAuthority
    {
        public Task<ModerationCaseReviewerAuthorization> AuthorizeReviewerAsync(
            Guid actorAccountId,
            ModerationCase moderationCase,
            ModerationCaseAction action,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ModerationCaseReviewerAuthorization.Denied(
                actorAccountId,
                moderationCase.ModuleScope,
                moderationCase.CaseId));
    }

    private sealed class StoredReportRepository(ModerationReport report) : IModerationReportRepository
    {
        public Task<ModerationReport?> FindByIdAsync(Guid reportId, string moduleScope, CancellationToken cancellationToken = default) =>
            Task.FromResult(report.ReportId == reportId && report.ModuleScope == moduleScope ? report : null);

        public Task AddAsync(ModerationReport stored, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StoredCaseRepository(ModerationCase moderationCase) : IModerationCaseRepository
    {
        private readonly ModerationCaseRecord _record = new(
            moderationCase,
            ModerationCaseLifecycleState.Assigned,
            1,
            1,
            1,
            assignedReviewerAccountId: ActorId);

        public Task<ModerationCaseOperationResult<ModerationCaseRecord>> OpenBoundCaseAsync(
            ModerationReport sourceReport,
            ModerationCase requestedCase,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Success, _record));

        public Task<ModerationCaseRecord?> GetCaseAsync(Guid caseId, string moduleScope, CancellationToken cancellationToken = default) =>
            Task.FromResult(_record.Case.CaseId == caseId && _record.Case.ModuleScope == moduleScope ? _record : null);

        public Task<ModerationCaseOperationResult<ModerationCaseRecord>> TryAssignReviewerAsync(
            Guid caseId,
            string moduleScope,
            Guid reviewerAccountId,
            long expectedCaseRevision,
            long expectedAssignmentRevision,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Conflict));

        public Task<ModerationCaseOperationResult<ModerationCaseRecord>> TryRecordDecisionAsync(
            Guid caseId,
            string moduleScope,
            Guid decisionId,
            ModerationCaseDecisionKind decisionKind,
            Guid reviewerAccountId,
            long expectedCaseRevision,
            long expectedAssignmentRevision,
            long expectedEvidenceRevision,
            DateTimeOffset decidedAtUtc,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Conflict));
    }

    private sealed class StubEvidenceReader : IModerationCaseEvidenceReader
    {
        public Task<ModerationCaseMinimizedEvidence?> ReadMinimizedEvidenceAsync(
            ModerationCaseRecord moderationCase,
            long expectedEvidenceRevision,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ModerationCaseMinimizedEvidence?>(null);
    }

    private sealed class StubAuditWriter : IModerationCaseAuditWriter
    {
        public List<ModerationCaseAuditEntry> Entries { get; } = [];

        public Task<bool> RecordAuditAsync(ModerationCaseAuditEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.FromResult(true);
        }
    }

    private sealed class AllowReviewerAuthority : IModerationCaseReviewerAuthority
    {
        public Task<ModerationCaseReviewerAuthorization> AuthorizeReviewerAsync(
            Guid actorAccountId,
            ModerationCase moderationCase,
            ModerationCaseAction action,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModerationCaseReviewerAuthorization(
                true,
                actorAccountId,
                Guid.NewGuid(),
                moderationCase.ModuleScope,
                moderationCase.CaseId));
    }

    private sealed class DecisionCapableCaseRepository(ModerationCase moderationCase, Guid assignedReviewerAccountId) : IModerationCaseRepository
    {
        public int TryRecordDecisionCalls { get; private set; }
        private readonly ModerationCaseRecord _record = new(
            moderationCase,
            ModerationCaseLifecycleState.Assigned,
            1,
            1,
            1,
            assignedReviewerAccountId: assignedReviewerAccountId);

        public Task<ModerationCaseOperationResult<ModerationCaseRecord>> OpenBoundCaseAsync(
            ModerationReport sourceReport,
            ModerationCase requestedCase,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Success, _record));

        public Task<ModerationCaseRecord?> GetCaseAsync(Guid caseId, string moduleScope, CancellationToken cancellationToken = default) =>
            Task.FromResult(_record.Case.CaseId == caseId && _record.Case.ModuleScope == moduleScope ? _record : null);

        public Task<ModerationCaseOperationResult<ModerationCaseRecord>> TryAssignReviewerAsync(
            Guid caseId,
            string moduleScope,
            Guid reviewerAccountId,
            long expectedCaseRevision,
            long expectedAssignmentRevision,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(ModerationCaseOutcome.Conflict));

        public Task<ModerationCaseOperationResult<ModerationCaseRecord>> TryRecordDecisionAsync(
            Guid caseId,
            string moduleScope,
            Guid decisionId,
            ModerationCaseDecisionKind decisionKind,
            Guid reviewerAccountId,
            long expectedCaseRevision,
            long expectedAssignmentRevision,
            long expectedEvidenceRevision,
            DateTimeOffset decidedAtUtc,
            CancellationToken cancellationToken = default)
        {
            TryRecordDecisionCalls++;
            return Task.FromResult(new ModerationCaseOperationResult<ModerationCaseRecord>(
                ModerationCaseOutcome.Success,
                new ModerationCaseRecord(
                    moderationCase,
                    ModerationCaseLifecycleState.Decided,
                    expectedCaseRevision + 1,
                    expectedAssignmentRevision,
                    expectedEvidenceRevision,
                    assignedReviewerAccountId: reviewerAccountId,
                    decisionId: decisionId,
                    decisionKind: decisionKind,
                    decisionActorAccountId: reviewerAccountId,
                    decidedAtUtc: decidedAtUtc)));
        }
    }

    private sealed class DecisionStubCurrentUser(Guid subject) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => subject;
        public string? Email => "reviewer@andril.example";
        public string? Role => "authenticated";
    }

    private sealed class DecisionStubOnboardingIdentity(Guid subject) : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid target) => target == subject;
    }

    private sealed class DecisionStubAccountRepo(Guid subject) : IAccountRepository
    {
        private readonly Account _account = Account.Create(subject, DateTimeOffset.UtcNow);
        public Task<Account?> FindBySubjectAsync(Guid s, CancellationToken cancellationToken = default) =>
            Task.FromResult<Account?>(s == subject ? _account : null);
        public Task<Account?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Account?>(null);
        public Task<Account> GetOrCreateAsync(Guid s, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class DelegateDecisionMfaReader(Func<bool> active) : IAdminCurrentMfaEvidenceReader
    {
        public Task<bool> HasCurrentMfaAsync(Guid verifiedSubject, CancellationToken cancellationToken = default) =>
            Task.FromResult(active());
    }

    private sealed class DecisionTestAuthHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization.ToString(), out var header) ||
                !Guid.TryParse(header.Parameter, out var subject))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, subject.ToString("D")),
                new Claim("sub", subject.ToString("D")),
                new Claim("role", "authenticated"),
                new Claim("is_anonymous", "false")
            };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
