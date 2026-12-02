using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.Common.Accounts.Onboarding;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Shared.Authentication;

namespace Andril.API.Authorization.Learning;

/// <summary>
/// Server-authoritative Learning Catalogue curation authority backed by M6 module admin grants,
/// verified current-session MFA (when configured), confirmed identity, and explicit Product approval reference (`B04-T09`).
/// Revalidates authorization both before executing and immediately before commit.
/// </summary>
public sealed class AdminPermissionBackedLearningCatalogueCurationAuthority(
    ICurrentUser currentUser,
    IOnboardingIdentity onboardingIdentity,
    IAdminPermissionReader permissions,
    string requiredPermission,
    IAdminCurrentMfaEvidenceReader? mfa = null) : ILearningCatalogueCurationAuthority
{
    public async Task<LearningCatalogueOutcome> WithAuthorizedPublicationAsync(
        Guid operationId,
        LearningCataloguePublication publication,
        Func<CancellationToken, Task<LearningCatalogueOutcome>> action,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(publication);
        ArgumentNullException.ThrowIfNull(action);

        if (operationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(publication.ApprovalReference) ||
            string.IsNullOrWhiteSpace(requiredPermission))
        {
            return LearningCatalogueOutcome.Denied;
        }

        var subject = await AuthorizeAsync(cancellationToken);
        if (subject is not Guid verifiedSubject)
            return LearningCatalogueOutcome.Denied;

        // Post-authorization revalidation immediately before delegating transactional publication commit.
        if (await AuthorizeAsync(cancellationToken) != verifiedSubject)
            return LearningCatalogueOutcome.Denied;

        return await action(cancellationToken);
    }

    private async Task<Guid?> AuthorizeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!currentUser.IsAuthenticated ||
            currentUser.UserId is not Guid subject ||
            subject == Guid.Empty ||
            !onboardingIdentity.IsConfirmedFor(subject))
        {
            return null;
        }

        try
        {
            if (mfa is not null && !await mfa.HasCurrentMfaAsync(subject, cancellationToken))
                return null;

            var granted = await permissions.HasPermissionAsync(
                subject.ToString("D"),
                requiredPermission,
                AdminModuleScope.Learning,
                cancellationToken);
            if (!granted)
                return null;

            if (mfa is not null && !await mfa.HasCurrentMfaAsync(subject, cancellationToken))
                return null;

            return currentUser.IsAuthenticated &&
                currentUser.UserId == subject &&
                onboardingIdentity.IsConfirmedFor(subject)
                ? subject
                : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
