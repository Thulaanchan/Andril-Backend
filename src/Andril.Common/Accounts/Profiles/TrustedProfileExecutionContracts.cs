using System.Data;
using Andril.Common.Accounts.Onboarding;
using Andril.Shared.Authentication;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.Common.Accounts.Profiles;

public sealed record TrustedProfileScope(Guid AccountId, string Module);

public enum TrustedProfileOperation
{
    InspectCompletion,
    Create,
    Read,
    Edit,
    ReadMedia,
    ReadMediaContent,
    WriteMedia,
    FinalizeMedia
}

public enum TrustedProfileDecisionOutcome
{
    Satisfied,
    Denied,
    Unavailable
}

public sealed record TrustedProfileOperationDecision(
    TrustedProfileDecisionOutcome Outcome,
    DateTimeOffset ValidUntilUtc,
    string? Reason = null);

/// <summary>
/// Authorizes a specific operation against a canonical account/module scope and lifecycle revision.
/// Implementations must verify current standing and operation eligibility and fail closed by default.
/// </summary>
public interface ITrustedProfileOperationAuthority
{
    Task<TrustedProfileOperationDecision> AuthorizeAsync(
        Guid subject,
        TrustedProfileScope scope,
        Guid? ownedProfileId,
        TrustedProfileOperation operation,
        long membershipRevision,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Fail-closed authority that always denies unless an explicit policy/standing authority is supplied.
/// </summary>
public sealed class FailClosedProfileOperationAuthority : ITrustedProfileOperationAuthority
{
    public static FailClosedProfileOperationAuthority Instance { get; } = new();

    public Task<TrustedProfileOperationDecision> AuthorizeAsync(
        Guid subject,
        TrustedProfileScope scope,
        Guid? ownedProfileId,
        TrustedProfileOperation operation,
        long membershipRevision,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new TrustedProfileOperationDecision(
            TrustedProfileDecisionOutcome.Denied,
            DateTimeOffset.MinValue,
            "explicit_authority_required"));
}

/// <summary>
/// Live caller-and-confirmation authority paired with database standing, lifecycle, and prerequisite checks.
/// Never synthesizes database standing; grants only a short-lived decision bounded by revalidation.
/// </summary>
public sealed class CanonicalOwnerProfileOperationAuthority(
    ICurrentUser user,
    IOnboardingIdentity identity,
    TimeProvider clock,
    TimeSpan? validityWindow = null) : ITrustedProfileOperationAuthority
{
    private readonly ICurrentUser _user = user ?? throw new ArgumentNullException(nameof(user));
    private readonly IOnboardingIdentity _identity = identity ?? throw new ArgumentNullException(nameof(identity));
    private readonly TimeProvider _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    private readonly TimeSpan _window = validityWindow is { } w && w > TimeSpan.Zero && w <= TimeSpan.FromMinutes(5)
        ? w
        : TimeSpan.FromSeconds(30);

    public Task<TrustedProfileOperationDecision> AuthorizeAsync(
        Guid subject,
        TrustedProfileScope scope,
        Guid? ownedProfileId,
        TrustedProfileOperation operation,
        long membershipRevision,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_user.IsAuthenticated
            || _user.UserId is not Guid caller
            || caller == Guid.Empty
            || caller != subject
            || !_identity.IsConfirmedFor(subject)
            || scope.AccountId == Guid.Empty
            || !ModuleNames.IsValid(scope.Module)
            || !Enum.IsDefined(operation)
            || membershipRevision <= 0
            || (ownedProfileId is null ? operation is not (TrustedProfileOperation.Create or TrustedProfileOperation.InspectCompletion) : ownedProfileId == Guid.Empty))
        {
            return Task.FromResult(new TrustedProfileOperationDecision(
                TrustedProfileDecisionOutcome.Denied,
                DateTimeOffset.MinValue,
                "invalid_caller_or_scope"));
        }

        var until = _clock.GetUtcNow().Add(_window);
        return Task.FromResult(new TrustedProfileOperationDecision(
            TrustedProfileDecisionOutcome.Satisfied,
            until));
    }
}

public sealed record TrustedProfileContext(
    Guid SubjectId,
    TrustedProfileScope Scope,
    Guid AccountId,
    PrivateModuleProfile? Profile,
    long MembershipRevision,
    DateTimeOffset AuthorizedAtUtc);

/// <summary>
/// Coordinates transactional canonical account, standing, module-lifecycle, prerequisite,
/// operation authority, post-await revalidation, and buffered release execution.
/// </summary>
public interface ITrustedProfileTransactionExecutor
{
    Task<T> ExecuteAsync<T>(
        string module,
        TrustedProfileOperation operation,
        ITrustedProfileOperationAuthority authority,
        Func<TrustedProfileContext, CancellationToken, Task<T>> access,
        Func<T, CancellationToken, Task>? release = null,
        CancellationToken cancellationToken = default,
        bool allowMissingProfileOnInspect = false,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted);
}
