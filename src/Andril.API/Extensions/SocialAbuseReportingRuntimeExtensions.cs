using System.Security.Claims;
using Andril.API.Authentication;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Moderation;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Social;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

/// <summary>
/// Opt-in composition root and HTTP endpoints for persisted Social abuse reporting (`B03-T23`).
/// Leaves `AddModerationReportAuthorization` (`DenyAllModerationReportAccessVerifier`) and `IModerationReportRepository`
/// inactive by default unless `SocialMatching:EnableAbuseReporting` is explicitly true.
/// </summary>
public static class SocialAbuseReportingRuntimeExtensions
{
    public static IServiceCollection AddVerifiedSocialAbuseReportingRuntime(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("SocialMatching:EnableAbuseReporting"))
            return services;

        if (!configuration.GetValue<bool>("SocialMatching:EnablePersistence"))
            throw new InvalidOperationException("Social abuse reporting requires SocialMatching:EnablePersistence to be true.");

        var runtimeRole = configuration["SocialQuestionnaire:RuntimeRole"] ?? configuration["SocialMatching:RuntimeRole"];
        if (string.IsNullOrWhiteSpace(runtimeRole))
            throw new InvalidOperationException("Social abuse reporting requires a configured restricted runtime database role.");

        services.AddSingleton(new SocialAbuseReportingRuntimeOptions(runtimeRole));
        services.AddHostedService<SocialAbuseReportingPrivilegeCheck>();

        services.TryAddScoped<PostgresSocialAbuseReportRepository>();
        services.TryAddScoped<IModerationReportRepository>(sp => sp.GetRequiredService<PostgresSocialAbuseReportRepository>());
        services.TryAddScoped<IModerationReportResourceAccessReader>(sp => sp.GetRequiredService<PostgresSocialAbuseReportRepository>());
        services.TryAddScoped<IModerationReportReporterProfileAccessReader, TrustedModerationReporterProfileAccessReader>();
        services.Replace(ServiceDescriptor.Scoped<IModerationReportAccessVerifier>(sp =>
            new CompositeModerationReportAccessVerifier(
                sp.GetRequiredService<IModerationReportReporterProfileAccessReader>(),
                sp.GetRequiredService<IModerationReportResourceAccessReader>())));
        services.TryAddScoped<ModerationReportSubmissionService>();

        return services;
    }

    public static WebApplication MapVerifiedSocialAbuseReportingRuntime(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<SocialAbuseReportingRuntimeOptions>() is null)
            return app;

        var group = app.MapGroup("/api/v1/social/safety/reports")
            .RequireAuthorization();

        group.MapPost("", async (
            SubmitSocialAbuseReportRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAccountRepository accounts,
            IPrivateProfileService profiles,
            ModerationReportSubmissionService submissionService,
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
                request.ReportId == Guid.Empty ||
                request.ReportedResourceId == Guid.Empty ||
                string.IsNullOrWhiteSpace(request.ReportedResourceType))
            {
                return Results.BadRequest(new { error = "invalid_social_abuse_report" });
            }

            var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
            var profile = account is null ? null : await profiles.GetAsync("social", cancellationToken);
            if (account is null || profile is null || profile.ProfileId == Guid.Empty)
                return Results.Forbid();

            ModerationReport report;
            try
            {
                report = new ModerationReport(
                    reportId: request.ReportId,
                    reporterModuleProfileId: profile.ProfileId,
                    reportedResourceId: request.ReportedResourceId,
                    reportedResourceType: request.ReportedResourceType,
                    moduleScope: "social",
                    submittedAtUtc: clock.GetUtcNow());
            }
            catch (Exception ex) when (ex is ArgumentException)
            {
                return Results.BadRequest(new { error = "invalid_social_abuse_report" });
            }

            bool submitted;
            try
            {
                submitted = await submissionService.SubmitAsync(account.Id, report, cancellationToken);
            }
            catch (ProfileAccessDeniedException)
            {
                return Results.Forbid();
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Forbid();
            }
            catch (InvalidOperationException)
            {
                return Results.Conflict(new { error = "social_abuse_report_rejected" });
            }

            return submitted
                ? Results.Created($"/api/v1/social/safety/reports/{report.ReportId:D}", new
                {
                    reportId = report.ReportId,
                    moduleScope = report.ModuleScope,
                    reportedResourceId = report.ReportedResourceId,
                    reportedResourceType = report.ReportedResourceType,
                    submittedAtUtc = report.SubmittedAtUtc
                })
                : Results.Forbid();
        });

        group.MapGet("/{reportId:guid}", async (
            Guid reportId,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IModerationReportRepository repository,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (reportId == Guid.Empty)
                return Results.BadRequest();

            try
            {
                var found = await repository.FindByIdAsync(reportId, "social", cancellationToken);
                return found is null
                    ? Results.NotFound()
                    : Results.Ok(new
                    {
                        reportId = found.ReportId,
                        reporterProfileId = found.ReporterModuleProfileId,
                        reportedResourceId = found.ReportedResourceId,
                        reportedResourceType = found.ReportedResourceType,
                        moduleScope = found.ModuleScope,
                        submittedAtUtc = found.SubmittedAtUtc
                    });
            }
            catch (ProfileAccessDeniedException)
            {
                return Results.Forbid();
            }
        });

        return app;
    }

    public sealed record SubmitSocialAbuseReportRequest(
        Guid ReportId,
        Guid ReportedResourceId,
        string ReportedResourceType);

    private sealed record SocialAbuseReportingRuntimeOptions(string Role);

    private sealed class SocialAbuseReportingPrivilegeCheck(
        IServiceScopeFactory scopes,
        SocialAbuseReportingRuntimeOptions runtime) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SocialDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('role', {runtime.Role}, true)", cancellationToken);
            var ready = await db.Database.SqlQuery<bool>($"""
                SELECT NOT EXISTS (
                    SELECT 1 FROM unnest(ARRAY[
                        'andril_social.can_submit_social_abuse_report(uuid,uuid,text)',
                        'andril_social.submit_social_abuse_report(uuid,uuid,uuid,uuid,text,timestamp with time zone)',
                        'andril_social.read_social_abuse_report(uuid,uuid)'
                    ]) AS required(signature)
                    WHERE NOT coalesce(has_function_privilege(to_regprocedure(required.signature), 'EXECUTE'), false))
                AND EXISTS (
                    SELECT 1 FROM pg_class r
                    WHERE r.oid = to_regclass('andril_social.social_moderation_reports')
                        AND row_security_active(r.oid)
                        AND NOT pg_has_role(current_user, r.relowner, 'MEMBER')
                        AND NOT has_any_column_privilege(r.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
                        AND NOT has_table_privilege(r.oid, 'DELETE,TRUNCATE')) AS "Value"
                """).SingleAsync(cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            if (!ready)
                throw new InvalidOperationException("Social abuse reporting database privileges are invalid.");
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
