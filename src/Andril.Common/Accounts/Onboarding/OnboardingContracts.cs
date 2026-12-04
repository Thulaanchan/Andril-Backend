using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.Common.Accounts.Onboarding;

/// <summary>Request-scoped evidence from the successful live identity check, not JWT metadata.</summary>
public interface IOnboardingIdentity
{
    bool IsConfirmedFor(Guid subject);
}

public interface IOnboardingStatusService
{
    Task<OnboardingStatus> GetAsync(CancellationToken cancellationToken = default);
}

public sealed record OnboardingProgress(bool IdentityVerified, bool AccountInitialized,
    bool DemographicsComplete, bool CurrentPoliciesAccepted, bool StarterModuleSelected)
{
    public bool PrivateProfileComplete { get; init; }
}

public sealed record OnboardingStatus(string NextStep, OnboardingProgress Progress,
    string? SelectedModule = null, string? BlockingDependency = null)
{
    public bool OnboardingComplete => SelectedModule is not null
        && ModuleNames.IsValid(SelectedModule)
        && Progress.IdentityVerified
        && Progress.AccountInitialized
        && Progress.DemographicsComplete
        && Progress.CurrentPoliciesAccepted
        && Progress.StarterModuleSelected
        && Progress.PrivateProfileComplete;

    public bool ModuleHomeAuthorized { get; init; }
}

public sealed class OnboardingDependencyException : Exception { }
