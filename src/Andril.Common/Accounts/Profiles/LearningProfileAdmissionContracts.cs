namespace Andril.Common.Accounts.Profiles;

public sealed record LearningProfileAdmissionResult(
    bool Admitted,
    Guid AccountId,
    Guid ProfileId,
    string? BlockingReason = null);

/// <summary>
/// Canonical Learning admission authority backed by verified account standing, active
/// <c>learning</c> lifecycle membership, prerequisite compliance, and valid private Learning profile state.
/// Never synthesizes grants or activates Learning Home when the module lifecycle is absent or inactive.
/// </summary>
public interface ILearningProfileAdmissionAuthority
{
    Task<LearningProfileAdmissionResult> EvaluateAdmissionAsync(CancellationToken cancellationToken = default);

    Task<T?> WithAdmittedOwnerAsync<T>(
        Func<Guid, Guid, CancellationToken, Task<T?>> access,
        CancellationToken cancellationToken = default,
        Guid? expectedAccountId = null,
        Func<T?, CancellationToken, Task>? release = null) where T : class;
}
