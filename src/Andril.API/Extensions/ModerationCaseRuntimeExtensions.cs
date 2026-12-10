using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Moderation;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Moderation;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Data.Common;

namespace Andril.API.Extensions;

/// <summary>
/// Opt-in PostgreSQL Moderation Case human-review runtime (`B03-T29`).
/// Gated strictly behind `Moderation:Cases:Enabled = true` (`false` by default).
/// Preserves M2 reviewer grant separation from ordinary admin permissions and keeps
/// unconfigured Calling/Push/LLM providers strictly fail-closed.
/// </summary>
public static class ModerationCaseRuntimeExtensions
{
    public static IServiceCollection AddVerifiedModerationCaseRuntime(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Moderation:Cases:Enabled"))
            return services;

        var connectionString = configuration.GetConnectionString("AndrilAccounts");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Moderation case runtime requires ConnectionStrings:AndrilAccounts.");

        services.AddDbContext<SocialRuntimeDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_SocialRuntime", "andril_social")));

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<PostgresModerationCaseStore>();
        services.TryAddScoped<IModerationReportRepository, DenyAllModerationReportRepository>();
        services.Replace(ServiceDescriptor.Scoped<IModerationCaseReviewerAuthority>(sp => sp.GetRequiredService<PostgresModerationCaseStore>()));
        services.Replace(ServiceDescriptor.Scoped<IModerationCaseRepository>(sp => sp.GetRequiredService<PostgresModerationCaseStore>()));
        services.Replace(ServiceDescriptor.Scoped<IModerationCaseEvidenceReader>(sp => sp.GetRequiredService<PostgresModerationCaseStore>()));
        services.Replace(ServiceDescriptor.Scoped<IModerationCaseAuditWriter>(sp => sp.GetRequiredService<PostgresModerationCaseStore>()));
        services.TryAddScoped<ModerationCaseCoordinationService>();
        services.AddSingleton(new ModerationCaseRuntimeOptions(true));

        return services;
    }

    public static WebApplication MapVerifiedModerationCaseRuntime(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<ModerationCaseRuntimeOptions>() is null)
            return app;

        var group = app.MapGroup("/api/v1/moderation/cases")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired());

        group.MapGet("", async (
            string moduleScope,
            int? limit,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAccountRepository accounts,
            PostgresModerationCaseStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated || currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
                return Results.Unauthorized();

            if (moduleScope is not ("learning" or "hobbies" or "social") ||
                (limit ?? 25) is < 1 or > 50)
                return Results.BadRequest(new { error = "invalid_moderation_queue_request" });

            if (!await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken))
                return Results.Forbid();

            var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
            if (account is null)
                return Results.Forbid();

            IReadOnlyList<ModerationCaseRecord>? records;
            try
            {
                records = await store.ListAuthorizedCasesAsync(
                    account.Id, moduleScope, limit ?? 25, cancellationToken);
            }
            catch (Exception error) when (error is DbException or TimeoutException
                or InvalidOperationException { InnerException: DbException or TimeoutException })
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Moderation queue unavailable.");
            }
            if (records is null ||
                !await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken) ||
                !currentUser.IsAuthenticated || currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
                return Results.Forbid();

            return Results.Ok(new { cases = records.Select(MapCaseSummary).ToArray() });
        });

        group.MapPost("", async (
            OpenBoundCaseHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAccountRepository accounts,
            ModerationCaseCoordinationService coordination,
            TimeProvider clock,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (request is null ||
                request.CaseId == Guid.Empty ||
                request.ReportId == Guid.Empty ||
                string.IsNullOrWhiteSpace(request.ModuleScope))
            {
                return Results.BadRequest(new { error = "invalid_moderation_case_request" });
            }

            if (!await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken))
                return Results.Forbid();

            var reports = httpContext.RequestServices.GetService<IModerationReportRepository>();
            if (reports is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
            if (account is null)
                return Results.Forbid();

            var sourceReport = await reports.FindByIdAsync(request.ReportId, request.ModuleScope, cancellationToken);
            if (sourceReport is null)
                return Results.Forbid();

            if (!await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken))
                return Results.Forbid();

            var modCase = new ModerationCase(request.CaseId, sourceReport.ReportId, request.ModuleScope, clock.GetUtcNow());
            var result = await coordination.OpenBoundCaseAsync(
                account.Id,
                sourceReport,
                modCase,
                cancellationToken,
                ct => HasCurrentReviewerSessionAndMfaAsync(httpContext, currentUser, onboardingIdentity, subject, ct));
            return result.Succeeded && result.Value is not null
                ? Results.Ok(MapCaseSummary(result.Value))
                : result.Outcome == ModerationCaseOutcome.Conflict
                    ? Results.Conflict(new { error = "moderation_case_conflict" })
                    : Results.Forbid();
        });

        group.MapGet("/{caseId:guid}", async (
            Guid caseId,
            string moduleScope,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAccountRepository accounts,
            IModerationCaseRepository repository,
            IModerationCaseReviewerAuthority reviewerAuthority,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (caseId == Guid.Empty || string.IsNullOrWhiteSpace(moduleScope))
                return Results.BadRequest(new { error = "invalid_moderation_case_request" });

            if (!await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken))
                return Results.Forbid();

            var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
            if (account is null)
                return Results.Forbid();

            var record = await repository.GetCaseAsync(caseId, moduleScope, cancellationToken);
            if (record is null)
                return Results.Forbid();

            var auth = await reviewerAuthority.AuthorizeReviewerAsync(
                account.Id, record.Case, ModerationCaseAction.InspectMetadata, cancellationToken);
            if (!auth.IsAuthorized ||
                !await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken))
            {
                return Results.Forbid();
            }

            return Results.Ok(MapCaseSummary(record));
        });

        group.MapPost("/{caseId:guid}/assign", async (
            Guid caseId,
            AssignReviewerHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAccountRepository accounts,
            ModerationCaseCoordinationService coordination,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (caseId == Guid.Empty ||
                request is null ||
                request.AssigneeReviewerAccountId == Guid.Empty ||
                string.IsNullOrWhiteSpace(request.ModuleScope))
            {
                return Results.BadRequest(new { error = "invalid_moderation_assign_request" });
            }

            if (!await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken))
                return Results.Forbid();

            var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
            if (account is null)
                return Results.Forbid();

            var result = await coordination.AssignReviewerAsync(
                account.Id,
                caseId,
                request.ModuleScope,
                request.AssigneeReviewerAccountId,
                request.ExpectedCaseRevision,
                request.ExpectedAssignmentRevision,
                cancellationToken,
                ct => HasCurrentReviewerSessionAndMfaAsync(httpContext, currentUser, onboardingIdentity, subject, ct));

            if (result.Succeeded &&
                !await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken))
            {
                return Results.Forbid();
            }

            return result.Succeeded && result.Value is not null
                ? Results.Ok(MapCaseSummary(result.Value))
                : result.Outcome == ModerationCaseOutcome.Conflict
                    ? Results.Conflict(new { error = "moderation_case_conflict" })
                    : Results.Forbid();
        });

        group.MapPost("/{caseId:guid}/evidence", async (
            Guid caseId,
            InspectCaseEvidenceHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAccountRepository accounts,
            ModerationCaseCoordinationService coordination,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (caseId == Guid.Empty || request is null || string.IsNullOrWhiteSpace(request.ModuleScope))
                return Results.BadRequest(new { error = "invalid_moderation_case_request" });

            if (!await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken))
                return Results.Forbid();

            var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
            if (account is null)
                return Results.Forbid();

            var result = await coordination.InspectEvidenceAsync(
                account.Id,
                caseId,
                request.ModuleScope,
                request.ExpectedEvidenceRevision,
                cancellationToken);

            if (result.Succeeded &&
                (!await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken) ||
                 VerifiedUserSubject.GetId(httpContext.User) != subject ||
                 !currentUser.IsAuthenticated ||
                 currentUser.UserId != subject))
            {
                return Results.Forbid();
            }

            return result.Succeeded && result.Value is not null
                ? Results.Ok(new
                {
                    caseId = result.Value.CaseId,
                    sourceReportId = result.Value.SourceReportId,
                    moduleScope = result.Value.ModuleScope,
                    evidenceRevision = result.Value.EvidenceRevision,
                    targetKind = result.Value.TargetKind,
                    minimizedSummaryDigest = result.Value.MinimizedSummaryDigest,
                    issuedAtUtc = result.Value.IssuedAtUtc
                })
                : Results.Forbid();
        });

        group.MapPost("/{caseId:guid}/decisions", async (
            Guid caseId,
            RecordCaseDecisionHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAccountRepository accounts,
            ModerationCaseCoordinationService coordination,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (caseId == Guid.Empty ||
                request is null ||
                request.DecisionId == Guid.Empty ||
                string.IsNullOrWhiteSpace(request.ModuleScope) ||
                !Enum.IsDefined(request.DecisionKind))
            {
                return Results.BadRequest(new { error = "invalid_moderation_decision_request" });
            }

            if (!await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken))
                return Results.Forbid();

            var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
            if (account is null)
                return Results.Forbid();

            var result = await coordination.RecordDecisionAsync(
                account.Id,
                caseId,
                request.ModuleScope,
                request.DecisionId,
                request.DecisionKind,
                request.ExpectedCaseRevision,
                request.ExpectedAssignmentRevision,
                request.ExpectedEvidenceRevision,
                cancellationToken,
                ct => HasCurrentReviewerSessionAndMfaAsync(httpContext, currentUser, onboardingIdentity, subject, ct));

            if (result.Succeeded &&
                !await HasCurrentReviewerSessionAndMfaAsync(httpContext, currentUser, onboardingIdentity, subject, cancellationToken))
            {
                return Results.Forbid();
            }

            return result.Succeeded && result.Value is not null
                ? Results.Ok(new
                {
                    caseId = result.Value.Case.CaseId,
                    moduleScope = result.Value.Case.ModuleScope,
                    state = result.Value.State.ToString(),
                    caseRevision = result.Value.CaseRevision,
                    decisionKind = result.Value.DecisionKind?.ToString(),
                    decidedAtUtc = result.Value.DecidedAtUtc
                })
                : result.Outcome == ModerationCaseOutcome.Conflict
                    ? Results.Conflict(new { error = "moderation_case_conflict" })
                    : Results.Forbid();
        });

        return app;
    }

    private static async Task<bool> HasRequiredReviewerMfaAsync(
        IServiceProvider services,
        Guid subject,
        CancellationToken cancellationToken)
    {
        var mfa = services.GetService<IAdminCurrentMfaEvidenceReader>();
        return mfa is not null && await mfa.HasCurrentMfaAsync(subject, cancellationToken);
    }

    private static async Task<bool> HasCurrentReviewerSessionAndMfaAsync(
        HttpContext httpContext,
        ICurrentUser currentUser,
        IOnboardingIdentity onboardingIdentity,
        Guid subject,
        CancellationToken cancellationToken)
    {
        return VerifiedUserSubject.GetId(httpContext.User) == subject &&
            currentUser.IsAuthenticated &&
            currentUser.UserId == subject &&
            onboardingIdentity.IsConfirmedFor(subject) &&
            await HasRequiredReviewerMfaAsync(httpContext.RequestServices, subject, cancellationToken);
    }

    private static object MapCaseSummary(ModerationCaseRecord record) => new
    {
        caseId = record.Case.CaseId,
        sourceReportId = record.Case.SourceReportId,
        moduleScope = record.Case.ModuleScope,
        state = record.State.ToString(),
        caseRevision = record.CaseRevision,
        assignmentRevision = record.AssignmentRevision,
        evidenceRevision = record.EvidenceRevision,
        assignedReviewerAccountId = record.AssignedReviewerAccountId,
        decisionKind = record.DecisionKind?.ToString(),
        decidedAtUtc = record.DecidedAtUtc
    };

    public sealed record OpenBoundCaseHttpRequest(
        Guid CaseId,
        Guid ReportId,
        string ModuleScope);

    public sealed record AssignReviewerHttpRequest(
        string ModuleScope,
        Guid AssigneeReviewerAccountId,
        long ExpectedCaseRevision,
        long ExpectedAssignmentRevision);

    public sealed record InspectCaseEvidenceHttpRequest(
        string ModuleScope,
        long ExpectedEvidenceRevision);

    public sealed record RecordCaseDecisionHttpRequest(
        string ModuleScope,
        Guid DecisionId,
        ModerationCaseDecisionKind DecisionKind,
        long ExpectedCaseRevision,
        long ExpectedAssignmentRevision,
        long ExpectedEvidenceRevision);

    private sealed class DenyAllModerationReportRepository : IModerationReportRepository
    {
        public Task AddAsync(ModerationReport report, CancellationToken cancellationToken = default) =>
            throw new UnauthorizedAccessException("Moderation report persistence is not enabled.");

        public Task<ModerationReport?> FindByIdAsync(Guid reportId, string moduleScope, CancellationToken cancellationToken = default) =>
            Task.FromResult<ModerationReport?>(null);
    }

    private sealed record ModerationCaseRuntimeOptions(bool Enabled);
}
