using System;
using System.Threading;
using System.Threading.Tasks;

namespace Andril.Shared.Contracts;

/// <summary>
/// Fail-closed default implementation of <see cref="IChatMatchAuthorizationVerifier"/>
/// denying all match authorization checks until explicit Social matching persistence is composed.
/// </summary>
public sealed class DenyAllChatMatchAuthorizationVerifier : IChatMatchAuthorizationVerifier
{
    public Task<bool> VerifyActiveMatchAsync(
        Guid initiatorProfileId,
        Guid recipientProfileId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(false);
    }
}
