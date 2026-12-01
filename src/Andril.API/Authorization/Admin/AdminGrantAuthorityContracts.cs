using System.Text.RegularExpressions;

namespace Andril.API.Authorization.Admin;

/// <summary>
/// External evidence MUST be derived from the existing verified Supabase session:
/// check current provider session, MFA factor/assurance, identity, expiry and revocation.
/// Never accept client asserted MFA, cached roles, or a boolean request parameter.
/// Unavailable evidence denies; this interface is not a second identity authority.
/// </summary>
public interface IAdminCurrentMfaEvidenceReader
{
    Task<bool> HasCurrentMfaAsync(Guid verifiedSubject, CancellationToken cancellationToken = default);
}

public sealed class DenyAllAdminCurrentMfaEvidenceReader : IAdminCurrentMfaEvidenceReader
{
    public Task<bool> HasCurrentMfaAsync(Guid verifiedSubject, CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}

/// <summary>
/// Separate, server-authoritative operator permission and target-case policy;
/// must be checked together with current MFA before any mutation.
/// No production implementation is registered by this foundation.
/// </summary>
public interface IAdminGrantMutationAuthority
{
    Task<bool> CanMutateAsync(Guid verifiedOperatorSubject, string permission, string? moduleScope,
        CancellationToken cancellationToken = default);
}

public sealed class DenyAllAdminGrantMutationAuthority : IAdminGrantMutationAuthority
{
    public Task<bool> CanMutateAsync(Guid verifiedOperatorSubject, string permission, string? moduleScope,
        CancellationToken cancellationToken = default) => Task.FromResult(false);
}

public enum AdminGrantChangeKind { Grant, Revoke }

public sealed record AdminGrantChangeRequest(
    Guid RequestKey, Guid TargetSubject, string Permission, string? ModuleScope,
    AdminGrantChangeKind Kind, DateTimeOffset? ExpiresAtUtc)
{
    public bool IsValid(DateTimeOffset now)
    {
        if (RequestKey == Guid.Empty || TargetSubject == Guid.Empty ||
            !Enum.IsDefined(Kind) || !AdminGrantPermission.IsValid(Permission) ||
            (ModuleScope is not null && !AdminModuleScope.IsValid(ModuleScope))) return false;
        return Kind == AdminGrantChangeKind.Revoke
            ? ExpiresAtUtc is null
            : ExpiresAtUtc is DateTimeOffset expiry && expiry > now &&
              expiry < DateTimeOffset.MaxValue && expiry > DateTimeOffset.MinValue;
    }
}

public static class AdminGrantPermission
{
    // Case-sensitive canonical permission keys, no wildcards or implicit role inheritance.
    public static bool IsValid(string? value) =>
        value is { Length: >= 3 and <= 120 } &&
        Regex.IsMatch(value, @"\A[a-zA-Z][a-zA-Z0-9]*(?:[._-][a-zA-Z0-9]+)+\z",
            RegexOptions.CultureInvariant);
}
