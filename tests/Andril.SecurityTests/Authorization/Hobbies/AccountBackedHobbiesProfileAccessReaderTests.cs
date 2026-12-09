using System.Data;
using Andril.API.Authorization.Hobbies;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Shared.Authentication;
using Xunit;

namespace Andril.SecurityTests.Authorization.Hobbies;

public sealed class AccountBackedHobbiesProfileAccessReaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CompleteActiveOwnedHobbiesProfile_ReturnsOwnedProfileId()
    {
        var f = new Fixture();
        var reader = f.CreateReader();

        var resolved = await reader.FindActiveOwnedHobbiesProfileIdAsync(f.Account.Id);

        Assert.Equal(f.Profile.Id, resolved);
        Assert.Equal(1, f.ExecutorCalls);
    }

    [Theory]
    [InlineData("unauthenticated")]
    [InlineData("unconfirmed")]
    [InlineData("empty-account-arg")]
    [InlineData("foreign-account-arg")]
    [InlineData("missing-profile")]
    [InlineData("incomplete-display-name")]
    [InlineData("denied-by-standing")]
    public async Task InvalidOrIncompleteOrUnauthorizedCaller_ReturnsNullFailClosed(string fault)
    {
        var f = new Fixture();
        var targetAccountId = f.Account.Id;

        switch (fault)
        {
            case "unauthenticated":
                f.IsAuthenticated = false;
                break;
            case "unconfirmed":
                f.Confirmed = false;
                break;
            case "empty-account-arg":
                targetAccountId = Guid.Empty;
                break;
            case "foreign-account-arg":
                targetAccountId = Guid.NewGuid();
                break;
            case "missing-profile":
                f.ProfileOverride = null;
                break;
            case "incomplete-display-name":
                f.ProfileOverride = PrivateModuleProfile.Create(f.Account.Id, "hobbies", Now);
                break;
            case "denied-by-standing":
                f.ThrowDenied = true;
                break;
        }

        var reader = f.CreateReader();
        var resolved = await reader.FindActiveOwnedHobbiesProfileIdAsync(targetAccountId);

        Assert.Null(resolved);
    }

    private sealed class Fixture : ICurrentUser, IOnboardingIdentity, IAccountRepository, ITrustedProfileTransactionExecutor
    {
        private readonly Guid _subject = Guid.NewGuid();
        internal Account Account { get; }
        internal PrivateModuleProfile Profile { get; }
        internal PrivateModuleProfile? ProfileOverride { get; set; }
        internal bool IsAuthenticated { get; set; } = true;
        internal bool Confirmed { get; set; } = true;
        internal bool ThrowDenied { get; set; }
        internal int ExecutorCalls { get; private set; }

        public Guid? UserId => IsAuthenticated ? _subject : null;
        bool ICurrentUser.IsAuthenticated => IsAuthenticated;

        public Fixture()
        {
            Account = Account.Create(_subject, Now);
            Profile = PrivateModuleProfile.Create(Account.Id, "hobbies", Now);
            Profile.SetDraftFields(new("Trail Explorer", null, "private"));
            ProfileOverride = Profile;
        }

        public bool IsConfirmedFor(Guid subject) => Confirmed && subject == _subject;

        public Task<Account?> FindBySubjectAsync(Guid subject, CancellationToken cancellationToken = default) =>
            Task.FromResult<Account?>(subject == _subject ? Account : null);

        public Task<Account> GetOrCreateAsync(Guid subject, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No account creation on read.");

        public Task<T> ExecuteAsync<T>(
            string module,
            TrustedProfileOperation operation,
            ITrustedProfileOperationAuthority authority,
            Func<TrustedProfileContext, CancellationToken, Task<T>> access,
            Func<T, CancellationToken, Task>? release = null,
            CancellationToken cancellationToken = default,
            bool allowMissingProfileOnInspect = false,
            IsolationLevel isolationLevel = IsolationLevel.ReadCommitted)
        {
            ExecutorCalls++;
            if (ThrowDenied)
                throw new ProfileAccessDeniedException();
            if (ProfileOverride is null)
                throw new ProfileMissingException();

            var ctx = new TrustedProfileContext(_subject, new(Account.Id, module), Account.Id, ProfileOverride, 1, Now);
            return access(ctx, cancellationToken);
        }

        internal AccountBackedHobbiesProfileAccessReader CreateReader()
        {
            var clock = new FixedClock();
            var completion = new HobbiesC04ProfileCompletionAuthority(this, this, this, clock);
            return new AccountBackedHobbiesProfileAccessReader(this, this, this, this, completion, clock);
        }

        private sealed class FixedClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}
