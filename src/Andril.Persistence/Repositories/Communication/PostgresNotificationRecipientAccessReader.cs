using Andril.Common.Accounts.Eligibility;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Communication;

/// <summary>
/// Authoritative PostgreSQL recipient scope reader for Notifications (`B03-T28`).
/// Resolves only an authenticated account's owned, active private module profile,
/// requiring 18+ age and explicit starter opt-in for Social. Fails closed on missing
/// or inactive state.
/// </summary>
public sealed class PostgresNotificationRecipientAccessReader(
    AccountsDbContext accounts,
    TimeProvider? clock = null)
    : INotificationRecipientAccessReader
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<NotificationModuleScope?> ResolveOwnedActiveScopeAsync(
        Guid authenticatedAccountId,
        NotificationModule module,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (authenticatedAccountId == Guid.Empty || !Enum.IsDefined(module))
            return null;

        var moduleKey = module switch
        {
            NotificationModule.Learning => "learning",
            NotificationModule.Hobbies => "hobbies",
            NotificationModule.Social => "social",
            _ => null
        };
        if (moduleKey is null)
            return null;

        var requireSocialOptIn = module == NotificationModule.Social;
        var row = await accounts.Database.SqlQuery<ScopeCandidateRow>($"""
            SELECT p.id AS "ProfileId",
                d.date_of_birth AS "DateOfBirth"
            FROM andril_identity.private_module_profiles p
            JOIN andril_identity.account_module_lifecycles l
                ON l.account_id = p.account_id AND l.module = p.module
            JOIN andril_identity.account_starter_memberships s
                ON s.account_id = p.account_id AND s.module = p.module
            LEFT JOIN andril_identity.account_owner_states o
                ON o.account_id = p.account_id
            LEFT JOIN andril_identity.account_demographics d
                ON d.account_id = p.account_id
            WHERE p.account_id = {authenticatedAccountId}
                AND p.module = {moduleKey}
                AND l.state = 'active'
                AND coalesce(o.state, 'Active') = 'Active'
                AND (NOT {requireSocialOptIn} OR s.social_opt_in_at_utc IS NOT NULL)
            """).SingleOrDefaultAsync(cancellationToken);

        if (row is null || row.ProfileId == Guid.Empty)
            return null;

        if (requireSocialOptIn)
        {
            if (row.DateOfBirth is not { } dob)
                return null;

            var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
            if (AgeEligibilityPolicy.CalculateAge(dob, today) < 18)
                return null;
        }

        return new NotificationModuleScope(module, row.ProfileId);
    }

    private sealed record ScopeCandidateRow(Guid ProfileId, DateOnly? DateOfBirth);
}
