using System.Data;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Persistence.Accounts;
using Andril.Shared.Authentication;
using Xunit;

namespace Andril.UnitTests.Common;

public sealed class TrustedProfileAuthoritiesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FailClosedProfileOperationAuthority_AlwaysDenies()
    {
        var scope = new TrustedProfileScope(Guid.NewGuid(), "hobbies");
        var decision = await FailClosedProfileOperationAuthority.Instance.AuthorizeAsync(
            Guid.NewGuid(), scope, Guid.NewGuid(), TrustedProfileOperation.Read, 1);

        Assert.Equal(TrustedProfileDecisionOutcome.Denied, decision.Outcome);
        Assert.Equal("explicit_authority_required", decision.Reason);
        Assert.True(decision.ValidUntilUtc <= Now);
    }

    [Theory]
    [InlineData(false, true, true, 1)]
    [InlineData(true, false, true, 1)]
    [InlineData(true, true, false, 1)]
    [InlineData(true, true, true, 0)]
    public async Task CanonicalOwnerProfileOperationAuthority_RejectsInvalidCallerConfirmationOrRevision(
        bool authenticated, bool sameSubject, bool confirmed, long revision)
    {
        var subject = Guid.NewGuid();
        var user = new StubUser(authenticated ? (sameSubject ? subject : Guid.NewGuid()) : null, authenticated);
        var identity = new StubIdentity(confirmed ? subject : Guid.NewGuid());
        var authority = new CanonicalOwnerProfileOperationAuthority(user, identity, new FixedTimeProvider(Now));

        var decision = await authority.AuthorizeAsync(
            subject,
            new TrustedProfileScope(Guid.NewGuid(), "learning"),
            Guid.NewGuid(),
            TrustedProfileOperation.Read,
            revision);

        Assert.Equal(TrustedProfileDecisionOutcome.Denied, decision.Outcome);
    }

    [Fact]
    public async Task HobbiesC04ProfileCompletionAuthority_EnforcesStandingLifecycleMissingAndFields()
    {
        var subject = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var user = new StubUser(subject, true);
        var identity = new StubIdentity(subject);
        var clock = new FixedTimeProvider(Now);
        var executor = new StubExecutor(subject, accountId, "hobbies", profile: null);
        var authority = new HobbiesC04ProfileCompletionAuthority(executor, user, identity, clock);

        // Missing profile inspects cleanly as private_profile_missing without creating a profile.
        var missing = await authority.ReadCompletionAsync();
        Assert.False(missing.IsComplete);
        Assert.Equal("private_profile_missing", missing.BlockingDependency);
        Assert.True(executor.LastAllowMissingOnInspect);

        // Restricted standing / inactive lifecycle deny cleanly.
        var completeProfile = PrivateModuleProfile.Create(accountId, "hobbies", Now);
        completeProfile.SetDraftFields(new("Trail Walker", "Enjoys coastal paths", "private"));
        Assert.Equal(new ProfileCompletionStatus("account_standing_restricted", false),
            authority.EvaluateProfile(completeProfile, lifecycleActive: true, standingAllowsAccess: false));
        Assert.Equal(new ProfileCompletionStatus("hobbies_lifecycle_inactive", false),
            authority.EvaluateProfile(completeProfile, lifecycleActive: false, standingAllowsAccess: true));

        // Invalid visibility/display name/module fail closed.
        var draftOnly = PrivateModuleProfile.Create(accountId, "hobbies", Now);
        Assert.Equal(new ProfileCompletionStatus("hobbies_display_name", false),
            authority.EvaluateProfile(draftOnly, lifecycleActive: true, standingAllowsAccess: true));

        typeof(PrivateModuleProfile).GetProperty(nameof(PrivateModuleProfile.Visibility))!.SetValue(completeProfile, "public");
        Assert.Equal(new ProfileCompletionStatus("hobbies_profile_visibility", false),
            authority.EvaluateProfile(completeProfile, lifecycleActive: true, standingAllowsAccess: true));

        typeof(PrivateModuleProfile).GetProperty(nameof(PrivateModuleProfile.Visibility))!.SetValue(completeProfile, "private");
        Assert.Equal(new ProfileCompletionStatus(null, true),
            authority.EvaluateProfile(completeProfile, lifecycleActive: true, standingAllowsAccess: true));

        var foreignModuleProfile = PrivateModuleProfile.Create(accountId, "learning", Now);
        Assert.Throws<ProfileAccessDeniedException>(() =>
            authority.EvaluateProfile(foreignModuleProfile, lifecycleActive: true, standingAllowsAccess: true));
    }

    [Fact]
    public async Task CanonicalLearningProfileAdmissionAuthority_DoesNotSynthesizeGrantsOrActivateHomeWhenDenied()
    {
        var subject = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var user = new StubUser(subject, true);
        var identity = new StubIdentity(subject);
        var clock = new FixedTimeProvider(Now);
        var failingExecutor = new ThrowingExecutor(new ProfileAccessDeniedException());
        var admission = new CanonicalLearningProfileAdmissionAuthority(failingExecutor, user, identity, clock);

        var evaluated = await admission.EvaluateAdmissionAsync();
        Assert.False(evaluated.Admitted);
        Assert.Equal("learning_admission_denied", evaluated.BlockingReason);

        var called = false;
        var owner = await admission.WithAdmittedOwnerAsync<object>((acc, prof, _) =>
        {
            called = true;
            return Task.FromResult<object?>(new { acc, prof });
        });
        Assert.Null(owner);
        Assert.False(called);

        // Missing profile evaluates safely as private_profile_missing.
        var missingExecutor = new StubExecutor(subject, accountId, "learning", profile: null);
        var missingAdmission = new CanonicalLearningProfileAdmissionAuthority(missingExecutor, user, identity, clock);
        var missingResult = await missingAdmission.EvaluateAdmissionAsync();
        Assert.False(missingResult.Admitted);
        Assert.Equal("private_profile_missing", missingResult.BlockingReason);
    }

    private sealed class StubUser(Guid? userId, bool isAuthenticated) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => isAuthenticated;
    }

    private sealed class StubIdentity(Guid confirmedSubject) : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid subject) => subject != Guid.Empty && subject == confirmedSubject;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubExecutor(Guid subject, Guid accountId, string module, PrivateModuleProfile? profile)
        : ITrustedProfileTransactionExecutor
    {
        public bool LastAllowMissingOnInspect { get; private set; }

        public Task<T> ExecuteAsync<T>(
            string requestedModule,
            TrustedProfileOperation operation,
            ITrustedProfileOperationAuthority authority,
            Func<TrustedProfileContext, CancellationToken, Task<T>> access,
            Func<T, CancellationToken, Task>? release = null,
            CancellationToken cancellationToken = default,
            bool allowMissingProfileOnInspect = false,
            IsolationLevel isolationLevel = IsolationLevel.ReadCommitted)
        {
            LastAllowMissingOnInspect = allowMissingProfileOnInspect;
            Assert.Equal(module, requestedModule);
            var ctx = new TrustedProfileContext(subject, new(accountId, module), accountId, profile, 1, Now);
            return access(ctx, cancellationToken);
        }
    }

    private sealed class ThrowingExecutor(Exception exception) : ITrustedProfileTransactionExecutor
    {
        public Task<T> ExecuteAsync<T>(
            string module,
            TrustedProfileOperation operation,
            ITrustedProfileOperationAuthority authority,
            Func<TrustedProfileContext, CancellationToken, Task<T>> access,
            Func<T, CancellationToken, Task>? release = null,
            CancellationToken cancellationToken = default,
            bool allowMissingProfileOnInspect = false,
            IsolationLevel isolationLevel = IsolationLevel.ReadCommitted) =>
            Task.FromException<T>(exception);
    }
}
