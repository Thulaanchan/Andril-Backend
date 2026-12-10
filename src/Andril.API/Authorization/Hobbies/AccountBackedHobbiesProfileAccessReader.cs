using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Hobbies.Interfaces;
using Andril.Shared.Authentication;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.API.Authorization.Hobbies;

/// <summary>
/// Production <see cref="IHobbiesGalleryProfileAccessReader"/> backed by canonical account lookup,
/// transactional owner/lifecycle/prerequisite verification, C04 profile completion checks, and
/// post-await caller/standing revalidation.
/// </summary>
public sealed class AccountBackedHobbiesProfileAccessReader(
    ICurrentUser currentUser,
    IOnboardingIdentity onboardingIdentity,
    IAccountRepository accounts,
    ITrustedProfileTransactionExecutor executor,
    IHobbiesC04ProfileCompletionAuthority completionAuthority,
    TimeProvider clock) : IHobbiesGalleryProfileAccessReader
{
    private readonly ICurrentUser _currentUser = currentUser ?? throw new ArgumentNullException(nameof(currentUser));
    private readonly IOnboardingIdentity _identity = onboardingIdentity ?? throw new ArgumentNullException(nameof(onboardingIdentity));
    private readonly IAccountRepository _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
    private readonly ITrustedProfileTransactionExecutor _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    private readonly IHobbiesC04ProfileCompletionAuthority _completion = completionAuthority ?? throw new ArgumentNullException(nameof(completionAuthority));
    private readonly CanonicalOwnerProfileOperationAuthority _authority = new(currentUser, onboardingIdentity, clock);

    public async Task<Guid?> FindActiveOwnedHobbiesProfileIdAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (accountId == Guid.Empty
            || !_currentUser.IsAuthenticated
            || _currentUser.UserId is not Guid subject
            || subject == Guid.Empty
            || !_identity.IsConfirmedFor(subject))
        {
            return null;
        }

        var account = await _accounts.FindBySubjectAsync(subject, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (account is null
            || account.Id != accountId
            || account.SupabaseUserId != subject)
        {
            return null;
        }

        try
        {
            return await _executor.ExecuteAsync<Guid?>(
                ModuleNames.Hobbies,
                TrustedProfileOperation.Read,
                _authority,
                (context, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (context.AccountId != accountId || context.Profile is null)
                        return Task.FromResult<Guid?>(null);

                    var status = _completion.EvaluateProfile(
                        context.Profile,
                        lifecycleActive: true,
                        standingAllowsAccess: true);

                    return Task.FromResult<Guid?>(status.IsComplete ? context.Profile.Id : null);
                },
                release: null,
                cancellationToken,
                allowMissingProfileOnInspect: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is ProfileAccessDeniedException
            or ProfileMissingException
            or StarterModuleAccountMissingException
            or OnboardingDependencyException
            or AccountAuthenticationRequiredException)
        {
            return null;
        }
    }
}
