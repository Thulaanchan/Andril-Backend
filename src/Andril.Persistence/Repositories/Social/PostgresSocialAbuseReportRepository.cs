using Andril.Common.Accounts;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Moderation;
using Andril.Persistence.DbContexts;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Social;

/// <summary>
/// Persists Social abuse/moderation reports under M2 verified account/profile transactions
/// and restricted PostgreSQL SECURITY DEFINER + FORCE RLS policies.
/// </summary>
public sealed class PostgresSocialAbuseReportRepository(
    AccountsDbContext accounts,
    IPrivateProfileService profiles,
    PostgresSocialQuestionnaireLifecycleRepository questionnaires,
    ICurrentUser currentUser)
    : IModerationReportRepository, IModerationReportResourceAccessReader
{
    public async Task<bool> CanReportAsync(
        Guid verifiedAccountId,
        ModerationReport report,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (verifiedAccountId == Guid.Empty ||
            report is null ||
            !string.Equals(report.ModuleScope, "social", StringComparison.Ordinal) ||
            report.ReporterModuleProfileId == Guid.Empty ||
            report.ReportedResourceId == Guid.Empty ||
            !await IsAccountMatchAsync(verifiedAccountId, cancellationToken))
        {
            return false;
        }

        return await InSocialScopeAsync(
            report.ReporterModuleProfileId,
            async (db, ct) => await db.Database.SqlQuery<bool>($"""
                SELECT andril_social.can_submit_social_abuse_report(
                    {report.ReporterModuleProfileId},
                    {report.ReportedResourceId},
                    {report.ReportedResourceType}) AS "Value"
                """).SingleAsync(ct),
            cancellationToken);
    }

    public async Task AddAsync(
        ModerationReport report,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(report.ModuleScope, "social", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Social abuse report repository only permits the social module.");

        var accountId = await ResolveVerifiedAccountIdAsync(cancellationToken)
            ?? throw new UnauthorizedAccessException("Verified Social account identity is required.");

        var persisted = await InSocialScopeAsync(
            report.ReporterModuleProfileId,
            async (db, ct) => await db.Database.SqlQuery<bool>($"""
                SELECT andril_social.submit_social_abuse_report(
                    {report.ReportId},
                    {accountId},
                    {report.ReporterModuleProfileId},
                    {report.ReportedResourceId},
                    {report.ReportedResourceType},
                    {report.SubmittedAtUtc}) AS "Value"
                """).SingleAsync(ct),
            cancellationToken);

        if (!persisted)
            throw new InvalidOperationException("Social abuse report submission was denied or conflicted.");
    }

    public async Task<ModerationReport?> FindByIdAsync(
        Guid reportId,
        string moduleScope,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reportId == Guid.Empty || !string.Equals(moduleScope, "social", StringComparison.Ordinal))
            return null;

        if (await ResolveVerifiedAccountIdAsync(cancellationToken) is null)
            return null;

        var profile = await profiles.GetAsync("social", cancellationToken);
        if (profile is null || profile.ProfileId == Guid.Empty)
            return null;

        return await InSocialScopeAsync<ModerationReport?>(
            profile.ProfileId,
            async (db, ct) =>
            {
                var row = await db.Database.SqlQuery<ReportRow>($"""
                    SELECT report_id AS "ReportId",
                        reporter_profile_id AS "ReporterProfileId",
                        reported_resource_id AS "ReportedResourceId",
                        reported_resource_type AS "ReportedResourceType",
                        module AS "Module",
                        submitted_at_utc AS "SubmittedAtUtc"
                    FROM andril_social.read_social_abuse_report({profile.ProfileId}, {reportId})
                    """).SingleOrDefaultAsync(ct);

                return row is null
                    ? null
                    : new ModerationReport(
                        row.ReportId,
                        row.ReporterProfileId,
                        row.ReportedResourceId,
                        row.ReportedResourceType,
                        row.Module,
                        row.SubmittedAtUtc);
            },
            cancellationToken);
    }

    private async Task<T> InSocialScopeAsync<T>(
        Guid profileId,
        Func<SocialDbContext, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        if (accounts.Database.CurrentTransaction is { SupportsSavepoints: true })
        {
            return await questionnaires.InAuthorizedTransactionAsync(profileId, action, cancellationToken);
        }

        return await profiles.WithAuthorizedProfileAsync(
            "social",
            profile =>
            {
                if (profile.ProfileId != profileId)
                    throw new ProfileAccessDeniedException();

                return questionnaires.InAuthorizedTransactionAsync(profile.ProfileId, action, cancellationToken);
            },
            cancellationToken);
    }

    private async Task<bool> IsAccountMatchAsync(Guid expectedAccountId, CancellationToken cancellationToken) =>
        await ResolveVerifiedAccountIdAsync(cancellationToken) == expectedAccountId;

    private async Task<Guid?> ResolveVerifiedAccountIdAsync(CancellationToken cancellationToken)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is not Guid subject || subject == Guid.Empty)
            return null;

        var id = await accounts.Accounts.AsNoTracking()
            .Where(a => a.SupabaseUserId == subject)
            .Select(a => (Guid?)a.Id)
            .SingleOrDefaultAsync(cancellationToken);
        return id is { } resolved && resolved != Guid.Empty ? resolved : null;
    }

    private sealed record ReportRow(
        Guid ReportId,
        Guid ReporterProfileId,
        Guid ReportedResourceId,
        string ReportedResourceType,
        string Module,
        DateTimeOffset SubmittedAtUtc);
}
