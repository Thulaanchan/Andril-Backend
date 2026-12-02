using Andril.API.Authentication;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Moderation;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Moderation;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
            .RequireAuthorization();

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

            var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
            if (account is null)
                return Results.Forbid();

            var result = await coordination.InspectEvidenceAsync(
                account.Id,
                caseId,
                request.ModuleScope,
                request.ExpectedEvidenceRevision,
                cancellationToken);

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
                cancellationToken);

            return result.Succeeded && result.Value is not null
                ? Results.Ok(new
                {
                    caseId = result.Value.Case.CaseId,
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

    private sealed record ModerationCaseRuntimeOptions(bool Enabled);
}
