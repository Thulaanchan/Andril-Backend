using Andril.Common.Accounts.Eligibility;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Common.Validators;
using Andril.Shared.Authentication;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.Common.Accounts.Onboarding;

public sealed record ModuleHomeStandingResult(
    bool StandingActive,
    bool LifecycleActive,
    string? BlockingDependency = null,
    string? NextStep = null,
    long LifecycleRevision = 0);

public sealed record ModuleHomeAdmissionDecision(
    bool Admitted,
    string Module,
    Guid AccountId,
    Guid? ProfileId,
    string NextStep,
    string? BlockingDependency = null,
    long LifecycleRevision = 0);

public sealed record ModuleHomeAdmissionResponse(
    string Module,
    bool Admitted,
    bool OnboardingComplete,
    bool ModuleHomeAuthorized,
    string NextStep,
    string? BlockingDependency = null);

public interface ILearningSetupCompletionReader
{
    Task<ProfileCompletionStatus> EvaluateSetupAsync(
        Guid accountId,
        Guid profileId,
        CancellationToken cancellationToken = default);
}

public interface IModuleHomeStandingAndLifecycleReader
{
    Task<ModuleHomeStandingResult> ReadStandingAndLifecycleAsync(
        Guid accountId,
        string module,
        CancellationToken cancellationToken = default);
}

public interface IModuleHomeAdmissionService
{
    Task<ModuleHomeAdmissionDecision> EvaluateAsync(
        string module,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Canonical three-module Home admission coordinator. Verifies live subject confirmation,
/// active account standing, active module lifecycle, starter/age/policy prerequisites,
/// canonical profile validity, and module-specific evidence inside one reusable flow.
/// </summary>
public sealed class ModuleHomeAdmissionService(
    ICurrentUser user,
    IOnboardingIdentity identity,
    IAccountRepository accounts,
    IStarterModuleRepository starterRepository,
    IPrivateProfileRepository profileRepository,
    IPolicyCatalogProvider catalog,
    TimeProvider clock,
    IModuleHomeStandingAndLifecycleReader standingAndLifecycle,
    ILearningSetupCompletionReader learningSetup) : IModuleHomeAdmissionService
{
    private readonly ICurrentUser _user = user ?? throw new ArgumentNullException(nameof(user));
    private readonly IOnboardingIdentity _identity = identity ?? throw new ArgumentNullException(nameof(identity));
    private readonly IAccountRepository _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
    private readonly IStarterModuleRepository _starterRepository = starterRepository ?? throw new ArgumentNullException(nameof(starterRepository));
    private readonly IPrivateProfileRepository _profileRepository = profileRepository ?? throw new ArgumentNullException(nameof(profileRepository));
    private readonly IPolicyCatalogProvider _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly TimeProvider _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    private readonly IModuleHomeStandingAndLifecycleReader _standingAndLifecycle = standingAndLifecycle ?? throw new ArgumentNullException(nameof(standingAndLifecycle));
    private readonly ILearningSetupCompletionReader _learningSetup = learningSetup ?? throw new ArgumentNullException(nameof(learningSetup));

    public async Task<ModuleHomeAdmissionDecision> EvaluateAsync(string module, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ModuleNames.IsValid(module))
            throw new ProfileValidationException();

        var subject = RequireConfirmedSubject();
        var account = await _accounts.FindBySubjectAsync(subject, cancellationToken);
        if (account is null)
            return new(false, module, Guid.Empty, null, "initialize_account", "account_missing");
        if (account.Id == Guid.Empty || account.SupabaseUserId != subject)
            throw new OnboardingDependencyException();

        var state = await _starterRepository.ReadAsync(account.Id, cancellationToken);
        var standing = await _standingAndLifecycle.ReadStandingAndLifecycleAsync(account.Id, module, cancellationToken);
        EnsureStillConfirmed(subject);

        if (!standing.StandingActive)
            return new(false, module, account.Id, null, standing.NextStep ?? "account_restricted", standing.BlockingDependency ?? "account_standing_restricted");

        if (state.Demographics is null || state.Demographics.AccountId != account.Id)
            return new(false, module, account.Id, null, "complete_demographics", "demographics_missing");

        ModuleAgeEligibility age;
        try
        {
            age = AgeEligibilityPolicy.Evaluate(state.Demographics.DateOfBirth, DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime));
        }
        catch (EligibilityValidationException)
        {
            return new(false, module, account.Id, null, "age_ineligible", "age_ineligible");
        }

        var moduleEligible = module switch
        {
            ModuleNames.Learning => age.Learning,
            ModuleNames.Hobbies => age.Hobbies,
            ModuleNames.Social => age.Social,
            _ => false
        };
        if (!moduleEligible)
            return new(false, module, account.Id, null, "age_ineligible", "age_ineligible");

        var currentCatalog = _catalog.GetCurrent();
        var hasTerms = state.Policies.Any(x => x.AccountId == account.Id && x.Action == PolicyActions.TermsAgreed && x.Version == currentCatalog.Terms.Version);
        var hasPrivacy = state.Policies.Any(x => x.AccountId == account.Id && x.Action == PolicyActions.PrivacyAcknowledged && x.Version == currentCatalog.Privacy.Version);
        if (!hasTerms || !hasPrivacy)
            return new(false, module, account.Id, null, "review_policies", "policies_incomplete");

        if (state.Membership is null)
            return new(false, module, account.Id, null, "select_starter", "starter_module_missing");

        if (state.Membership.Module != module && !standing.LifecycleActive)
            return new(false, module, account.Id, null, standing.NextStep ?? "activate_module", standing.BlockingDependency ?? "module_not_active", standing.LifecycleRevision);

        if (module == ModuleNames.Social && state.Membership.Module == ModuleNames.Social && state.Membership.SocialOptInAtUtc is null)
            return new(false, module, account.Id, null, "select_starter", "social_opt_in_required");

        if (!standing.LifecycleActive)
        {
            return new(
                false,
                module,
                account.Id,
                null,
                standing.NextStep ?? "activate_module",
                standing.BlockingDependency ?? "module_lifecycle_inactive",
                standing.LifecycleRevision);
        }

        PrivateModuleProfile? profile;
        try
        {
            profile = await _profileRepository.ReadAsync(
                account.Id,
                module,
                s => PrivateProfileService.ValidatePrerequisites(account.Id, module, s, _catalog, _clock),
                cancellationToken);
        }
        catch (ProfileAccessDeniedException)
        {
            return new(false, module, account.Id, null, "profile_setup", "module_prerequisites_denied", standing.LifecycleRevision);
        }

        if (profile is null)
            return new(false, module, account.Id, null, "create_private_profile", "private_profile_missing", standing.LifecycleRevision);

        if (profile.Id == Guid.Empty || profile.AccountId != account.Id || profile.Module != module)
            throw new OnboardingDependencyException();

        var completion = module switch
        {
            ModuleNames.Social => EvaluateSocial(profile),
            ModuleNames.Hobbies => HobbiesC04ProfileCompletionAuthority.EvaluateC04Profile(profile, standing.LifecycleActive, standing.StandingActive),
            ModuleNames.Learning => await EvaluateLearningAsync(account.Id, profile, cancellationToken),
            _ => throw new ProfileValidationException()
        };

        EnsureStillConfirmed(subject);
        var freshStanding = await _standingAndLifecycle.ReadStandingAndLifecycleAsync(account.Id, module, cancellationToken);
        EnsureStillConfirmed(subject);

        if (!freshStanding.StandingActive || !freshStanding.LifecycleActive || freshStanding.LifecycleRevision != standing.LifecycleRevision)
        {
            return new(
                false,
                module,
                account.Id,
                profile.Id,
                freshStanding.NextStep ?? "activate_module",
                freshStanding.BlockingDependency ?? "stale_module_authorization",
                freshStanding.LifecycleRevision);
        }

        if (!completion.IsComplete || completion.BlockingDependency is not null)
        {
            return new(
                false,
                module,
                account.Id,
                profile.Id,
                "complete_module_setup",
                completion.BlockingDependency ?? "module_setup_incomplete",
                freshStanding.LifecycleRevision);
        }

        return new(true, module, account.Id, profile.Id, "onboarding_complete", null, freshStanding.LifecycleRevision);
    }

    private static ProfileCompletionStatus EvaluateSocial(PrivateModuleProfile profile)
    {
        if (!string.Equals(profile.Visibility, "private", StringComparison.Ordinal))
            return new("social_profile_visibility");

        return PrivateProfileFieldValidator.TryNormalizeDisplayName(profile.DisplayName, out var normalized)
            && string.Equals(normalized, profile.DisplayName, StringComparison.Ordinal)
            ? new(null, true)
            : new("social_display_name");
    }

    private async Task<ProfileCompletionStatus> EvaluateLearningAsync(
        Guid accountId,
        PrivateModuleProfile profile,
        CancellationToken ct)
    {
        var profileStatus = PrivateProfileCompletionReader.EvaluateLearningProfile(profile);
        if (!profileStatus.IsComplete || profileStatus.BlockingDependency is not null)
            return profileStatus;

        return await _learningSetup.EvaluateSetupAsync(accountId, profile.Id, ct);
    }

    private Guid RequireConfirmedSubject()
    {
        if (!_user.IsAuthenticated || _user.UserId is not Guid subject || subject == Guid.Empty)
            throw new AccountAuthenticationRequiredException();
        if (!_identity.IsConfirmedFor(subject))
            throw new OnboardingDependencyException();
        return subject;
    }

    private void EnsureStillConfirmed(Guid expectedSubject)
    {
        if (!_user.IsAuthenticated || _user.UserId != expectedSubject || !_identity.IsConfirmedFor(expectedSubject))
            throw new OnboardingDependencyException();
    }
}
