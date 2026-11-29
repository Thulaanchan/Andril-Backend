using System;
using System.Threading;
using System.Threading.Tasks;

namespace Andril.Shared.Contracts;

/// <summary>
/// Authoritative cross-member interface verifying active mutual-match standing
/// between two Social profiles before opening or transmitting messages in realtime chat (M4/M5).
/// </summary>
public interface IChatMatchAuthorizationVerifier
{
    /// <summary>
    /// Asynchronously verifies whether an active, non-revoked mutual match exists
    /// between the initiator and recipient Social profiles, with zero active safety blocks.
    /// </summary>
    /// <param name="initiatorProfileId">The profile ID of the user initiating or sending the message.</param>
    /// <param name="recipientProfileId">The profile ID of the target recipient.</param>
    /// <param name="cancellationToken">A token to observe for operation cancellation.</param>
    /// <returns><c>true</c> if an active, authorized mutual match exists; otherwise, <c>false</c>.</returns>
    Task<bool> VerifyActiveMatchAsync(
        Guid initiatorProfileId,
        Guid recipientProfileId,
        CancellationToken cancellationToken = default);
}
