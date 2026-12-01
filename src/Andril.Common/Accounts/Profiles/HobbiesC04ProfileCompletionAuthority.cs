using Andril.Common.Accounts.Onboarding;
using Andril.Common.Validators;
using Andril.Shared.Authentication;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.Common.Accounts.Profiles;

/// <summary>
/// Canonical Hobbies C04 private profile completion evaluator and transactional inspector.
/// Never auto-creates missing profiles or mints module access capabilities on inspection.
/// </summary>
public interface IHobbiesC04ProfileCompletionAuthority
{
    Task<ProfileCompletionStatus> ReadCompletionAsync(CancellationToken cancellationToken = default);
    ProfileCompletionStatus EvaluateProfile(PrivateModuleProfile? profile, bool lifecycleActive, bool standingAllowsAccess);
}

public sealed class HobbiesC04ProfileCompletionAuthority(
    ITrustedProfileTransactionExecutor executor,
    ICurrentUser user,
    IOnboardingIdentity identity,
    TimeProvider clock) : IHobbiesC04ProfileCompletionAuthority
{
    private readonly ITrustedProfileTransactionExecutor _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    private readonly CanonicalOwnerProfileOperationAuthority _authority = new(user, identity, clock);

    public Task<ProfileCompletionStatus> ReadCompletionAsync(CancellationToken cancellationToken = default) =>
        _executor.ExecuteAsync(
            ModuleNames.Hobbies,
            TrustedProfileOperation.InspectCompletion,
            _authority,
            (context, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(EvaluateProfile(context.Profile, lifecycleActive: true, standingAllowsAccess: true));
            },
            release: null,
            cancellationToken,
            allowMissingProfileOnInspect: true);

    public ProfileCompletionStatus EvaluateProfile(
        PrivateModuleProfile? profile,
        bool lifecycleActive,
        bool standingAllowsAccess) =>
        EvaluateC04Profile(profile, lifecycleActive, standingAllowsAccess);

    public static ProfileCompletionStatus EvaluateC04Profile(
        PrivateModuleProfile? profile,
        bool lifecycleActive,
        bool standingAllowsAccess)
    {
        if (!standingAllowsAccess)
            return new("account_standing_restricted", IsComplete: false);

        if (!lifecycleActive)
            return new("hobbies_lifecycle_inactive", IsComplete: false);

        if (profile is null)
            return new("private_profile_missing", IsComplete: false);

        if (profile.Id == Guid.Empty
            || profile.AccountId == Guid.Empty
            || profile.Module != ModuleNames.Hobbies)
        {
            throw new ProfileAccessDeniedException();
        }

        if (!string.Equals(profile.Visibility, "private", StringComparison.Ordinal))
            return new("hobbies_profile_visibility", IsComplete: false);

        if (!PrivateProfileFieldValidator.TryNormalizeDisplayName(profile.DisplayName, out var normalized)
            || !string.Equals(normalized, profile.DisplayName, StringComparison.Ordinal))
        {
            return new("hobbies_display_name", IsComplete: false);
        }

        if (!PrivateProfileFieldValidator.IsValidBio(profile.Bio))
            return new("hobbies_profile_bio", IsComplete: false);

        return new(null, IsComplete: true);
    }
}
