using System.Data.Common;
using Andril.API.Authorization.Admin;
using Andril.Common.Accounts.Onboarding;
using Andril.Hobbies.Map.Contributions;
using Andril.Hobbies.Map.Places;
using Andril.Persistence.Repositories.Hobbies;
using Andril.Shared.Authentication;

namespace Andril.API.Authorization.Hobbies;

/// <summary>
/// Server-authoritative moderation and attraction lifecycle authorization backed by M6 Admin permissions
/// and confirmed onboarding identity. Never accepts client-asserted role headers or flags.
/// </summary>
internal sealed class AdminPermissionBackedMapModerationAuthorization(
    ICurrentUser currentUser,
    IOnboardingIdentity onboardingIdentity,
    IAdminPermissionReader permissions,
    string requiredPermission)
    : IMapModerationAuthorization, IMapModerationTransactionAuthorization, IMapAttractionManagementAuthorization
{
    public Task<bool> CanReviewAsync(Guid reviewerSubject, MapModerationScope scope, CancellationToken cancellationToken) =>
        AuthorizeCoreAsync(reviewerSubject, scope, cancellationToken);

    public async Task<bool> CanReviewAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid reviewer,
        MapModerationScope scope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!await AuthorizeCoreAsync(reviewer, scope, cancellationToken))
            return false;

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT set_config('andril.reviewer_subject', $1, true)";
        var param = cmd.CreateParameter();
        param.Value = reviewer.ToString("D");
        cmd.Parameters.Add(param);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    public async Task<MapAttractionManagementAuthorizationResult> AuthorizeAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid attractionId,
        bool requestedIsActive,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();

        if (!currentUser.IsAuthenticated || currentUser.UserId is not Guid subject || subject == Guid.Empty
            || attractionId == Guid.Empty || !onboardingIdentity.IsConfirmedFor(subject))
            return new(MapAttractionManagementAuthorizationOutcome.Denied);

        try
        {
            var granted = await permissions.HasPermissionAsync(
                subject.ToString("D"), requiredPermission, AdminModuleScope.Hobbies, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (!granted || !currentUser.IsAuthenticated || currentUser.UserId != subject || !onboardingIdentity.IsConfirmedFor(subject))
                return new(MapAttractionManagementAuthorizationOutcome.Denied);

            return new(MapAttractionManagementAuthorizationOutcome.Satisfied,
                new(subject, attractionId, requestedIsActive));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new(MapAttractionManagementAuthorizationOutcome.Unavailable);
        }
    }

    private async Task<bool> AuthorizeCoreAsync(
        Guid reviewerSubject,
        MapModerationScope scope,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reviewerSubject == Guid.Empty
            || scope.AttractionId == Guid.Empty
            || scope.ContributionId == Guid.Empty
            || !currentUser.IsAuthenticated
            || currentUser.UserId is not Guid subject
            || subject != reviewerSubject
            || !onboardingIdentity.IsConfirmedFor(subject))
        {
            return false;
        }

        try
        {
            var granted = await permissions.HasPermissionAsync(
                subject.ToString("D"), requiredPermission, AdminModuleScope.Hobbies, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return granted && currentUser.IsAuthenticated && currentUser.UserId == subject && onboardingIdentity.IsConfirmedFor(subject);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
