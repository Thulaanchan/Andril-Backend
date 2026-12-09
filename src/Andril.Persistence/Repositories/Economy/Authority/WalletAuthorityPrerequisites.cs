namespace Andril.Persistence.Repositories.Economy.Authority;

// Gated preparatory component, NOT an IPhase04FinancialAuthority implementation.
// These internal observations must come from accepted, coordinated source readers.
// Matching revisions alone do not establish synchronization with external Supabase.
// Nothing here registers a service, bootstraps a session, writes eligibility or
// grants permission to release a wallet response. There is no HTTP binding.
internal sealed record WalletAuthorityRequest(Guid Subject, Guid Account, Guid Session);

internal sealed record SessionAuthorityObservation(
    Guid Subject, Guid Account, Guid Session, DateTimeOffset ExpiresAt,
    bool Revoked, long ObservedRevision, long CurrentRevision);

internal sealed record AccountAuthorityObservation(
    Guid Subject, Guid Account, string LifecycleState, bool Confirmed,
    bool? WalletReadEligible, long LifecycleRevision, long CurrentLifecycleRevision,
    long EligibilityRevision, long CurrentEligibilityRevision);

internal enum WalletAuthorityPrerequisiteResult { Unavailable, Denied, Satisfied }

internal static class WalletAuthorityPrerequisites
{
    // Necessary evidence checks only. A caller must separately establish trusted
    // provenance, provider synchronization and the accepted read-release fence.
    // Module activation, Premium and demographic policy are deliberately absent.
    internal static WalletAuthorityPrerequisiteResult Check(
        WalletAuthorityRequest request, SessionAuthorityObservation? session,
        AccountAuthorityObservation? account, DateTimeOffset authoritativeNow)
    {
        if (request.Subject == Guid.Empty || request.Account == Guid.Empty || request.Session == Guid.Empty)
            return WalletAuthorityPrerequisiteResult.Denied;
        if (session is null || account is null || account.WalletReadEligible is null)
            return WalletAuthorityPrerequisiteResult.Unavailable;
        if (session.ObservedRevision <= 0 || session.CurrentRevision <= 0
            || account.LifecycleRevision <= 0 || account.CurrentLifecycleRevision <= 0
            || account.EligibilityRevision <= 0 || account.CurrentEligibilityRevision <= 0)
            return WalletAuthorityPrerequisiteResult.Unavailable;
        if (session.Subject != request.Subject || session.Account != request.Account || session.Session != request.Session
            || account.Subject != request.Subject || account.Account != request.Account
            || session.Revoked || session.ExpiresAt <= authoritativeNow
            || session.ObservedRevision != session.CurrentRevision
            || account.LifecycleRevision != account.CurrentLifecycleRevision
            || account.EligibilityRevision != account.CurrentEligibilityRevision
            || !account.Confirmed || account.WalletReadEligible != true)
            return WalletAuthorityPrerequisiteResult.Denied;
        return account.LifecycleState switch
        {
            "Active" => WalletAuthorityPrerequisiteResult.Satisfied,
            "Suspended" or "Deactivated" or "Deleted" => WalletAuthorityPrerequisiteResult.Denied,
            _ => WalletAuthorityPrerequisiteResult.Unavailable
        };
    }
}
