using Andril.Persistence.Repositories.Economy.Authority;
using Xunit;

namespace Andril.UnitTests.Economy;

public sealed class WalletAuthorityPrerequisitesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
    private static readonly WalletAuthorityRequest Request = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static SessionAuthorityObservation Session => new(Request.Subject, Request.Account, Request.Session, Now.AddMinutes(1), false, 1, 1);
    private static AccountAuthorityObservation Account => new(Request.Subject, Request.Account, "Active", true, true, 1, 1, 1, 1);

    [Fact]
    public void MatchingCurrentEvidenceSatisfiesPrerequisitesWithoutAnyModuleOrPremiumInput()
        => Assert.Equal(WalletAuthorityPrerequisiteResult.Satisfied, WalletAuthorityPrerequisites.Check(Request, Session, Account, Now));

    [Theory]
    [InlineData("subject")]
    [InlineData("account")]
    [InlineData("session")]
    public void EmptyRequestIdentityNeverSatisfiesPrerequisites(string part)
    {
        var request = part switch { "subject" => Request with { Subject = Guid.Empty }, "account" => Request with { Account = Guid.Empty }, _ => Request with { Session = Guid.Empty } };
        Assert.Equal(WalletAuthorityPrerequisiteResult.Denied, WalletAuthorityPrerequisites.Check(request, Session, Account, Now));
    }

    [Theory]
    [InlineData("session-subject")]
    [InlineData("session-account")]
    [InlineData("session-id")]
    [InlineData("account-subject")]
    [InlineData("account-id")]
    public void EveryObservationMustBelongToTheSameVerifiedRequest(string mismatch)
    {
        var session = mismatch switch { "session-subject" => Session with { Subject = Guid.NewGuid() }, "session-account" => Session with { Account = Guid.NewGuid() }, "session-id" => Session with { Session = Guid.NewGuid() }, _ => Session };
        var account = mismatch switch { "account-subject" => Account with { Subject = Guid.NewGuid() }, "account-id" => Account with { Account = Guid.NewGuid() }, _ => Account };
        Assert.Equal(WalletAuthorityPrerequisiteResult.Denied, WalletAuthorityPrerequisites.Check(Request, session, account, Now));
    }

    [Theory]
    [InlineData("Suspended", "Denied")]
    [InlineData("Deactivated", "Denied")]
    [InlineData("Deleted", "Denied")]
    [InlineData("", "Unavailable")]
    [InlineData("active", "Unavailable")]
    [InlineData("Restricted", "Unavailable")]
    public void OnlyTheExistingExactActiveStateCanSatisfyPrerequisites(string state, string expected)
        => Assert.Equal(expected, WalletAuthorityPrerequisites.Check(Request, Session, Account with { LifecycleState = state }, Now).ToString());

    [Theory]
    [InlineData("absent-session")]
    [InlineData("absent-account")]
    [InlineData("unknown-eligibility")]
    [InlineData("session-revision")]
    [InlineData("current-session-revision")]
    [InlineData("lifecycle-revision")]
    [InlineData("current-lifecycle-revision")]
    [InlineData("eligibility-revision")]
    [InlineData("current-eligibility-revision")]
    public void MissingOrMalformedAuthorityNeverBecomesAnUnrestrictedDefault(string missing)
    {
        var session = missing switch { "absent-session" => null, "session-revision" => Session with { ObservedRevision = 0 }, "current-session-revision" => Session with { CurrentRevision = -1 }, _ => Session };
        var account = missing switch
        {
            "absent-account" => null, "unknown-eligibility" => Account with { WalletReadEligible = null },
            "lifecycle-revision" => Account with { LifecycleRevision = 0 }, "current-lifecycle-revision" => Account with { CurrentLifecycleRevision = 0 },
            "eligibility-revision" => Account with { EligibilityRevision = -1 }, "current-eligibility-revision" => Account with { CurrentEligibilityRevision = 0 }, _ => Account
        };
        Assert.Equal(WalletAuthorityPrerequisiteResult.Unavailable, WalletAuthorityPrerequisites.Check(Request, session, account, Now));
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("expires-now")]
    [InlineData("expired")]
    [InlineData("unconfirmed")]
    [InlineData("restricted")]
    [InlineData("stale-session")]
    [InlineData("stale-lifecycle")]
    [InlineData("stale-eligibility")]
    public void CurrentDenialOrChangedEvidenceCannotReuseAnEarlierSatisfiedCheck(string changed)
    {
        Assert.Equal(WalletAuthorityPrerequisiteResult.Satisfied, WalletAuthorityPrerequisites.Check(Request, Session, Account, Now));
        var session = changed switch { "revoked" => Session with { Revoked = true }, "expires-now" => Session with { ExpiresAt = Now }, "expired" => Session with { ExpiresAt = Now.AddTicks(-1) }, "stale-session" => Session with { CurrentRevision = 2 }, _ => Session };
        var account = changed switch { "unconfirmed" => Account with { Confirmed = false }, "restricted" => Account with { WalletReadEligible = false }, "stale-lifecycle" => Account with { CurrentLifecycleRevision = 2 }, "stale-eligibility" => Account with { CurrentEligibilityRevision = 2 }, _ => Account };
        Assert.Equal(WalletAuthorityPrerequisiteResult.Denied, WalletAuthorityPrerequisites.Check(Request, session, account, Now));
    }
}
