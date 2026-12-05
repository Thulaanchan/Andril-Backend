using Andril.API.Extensions;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.AI;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;

namespace Andril.API.Authorization.Social;

/// <summary>
/// Composes the current provider session with the local transaction-held revocation
/// fence. A successful observation is only one prerequisite for contextual consent;
/// it grants neither conversation access, interaction intent, nor provider dispatch.
/// This component is not registered as a complete consent authority.
/// </summary>
internal sealed class SocialContextualSessionAuthority(
    ICurrentUser currentUser,
    IOnboardingIdentity identity,
    IHttpContextAccessor accessor,
    TimeProvider clock,
    IProviderCurrentSessionReader? provider)
{
    public async Task<bool> VerifyAsync(SocialDbContext database, Guid accountId, Guid sessionId,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        token.ThrowIfCancellationRequested();

        if (provider is null || accountId == Guid.Empty || sessionId == Guid.Empty ||
            !TryReadBinding(out var subject, out var boundSession) || boundSession != sessionId)
            return false;

        // Establish the local revocation fence before calling the independent provider.
        // This method must use the existing consent transaction, never a new database context.
        var local = new PostgresSocialConsentLocalSessionFence(currentUser,
            () => TryReadBinding(out var currentSubject, out var currentSession) &&
                currentSubject == subject ? currentSession : null);
        if (!await local.VerifyAsync(database, accountId, sessionId, token))
            return false;

        ProviderCurrentSession observation;
        try
        {
            observation = await provider.ReadAsync(subject, sessionId, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Do not disclose provider configuration or transport errors to the client.
            token.ThrowIfCancellationRequested();
            return false;
        }

        token.ThrowIfCancellationRequested();
        if (!IsCurrent(observation, subject, sessionId) ||
            !TryReadBinding(out var confirmedSubject, out var confirmedSession) ||
            confirmedSubject != subject || confirmedSession != sessionId)
            return false;

        // Recheck local expiration and caller binding after the provider observation.
        // The shared local lock remains held until the caller completes its transaction.
        if (!await local.VerifyAsync(database, accountId, sessionId, token))
            return false;

        return IsCurrent(observation, subject, sessionId) &&
            TryReadBinding(out confirmedSubject, out confirmedSession) &&
            confirmedSubject == subject && confirmedSession == sessionId;
    }

    private bool TryReadBinding(out Guid subject, out Guid session)
    {
        subject = Guid.Empty;
        session = Guid.Empty;
        var context = accessor.HttpContext;
        if (context is null || context.User.Identity?.IsAuthenticated != true ||
            context.User.FindAll("exp").Count() != 1)
            return false;
        return AccountSessionRuntimeExtensions.TryReadSessionClaims(
            context, currentUser, identity, clock, out subject, out session, out _);
    }

    private bool IsCurrent(ProviderCurrentSession? observation, Guid subject, Guid session) =>
        observation is { Valid: true } &&
        observation.Subject == subject && observation.Session == session &&
        (observation.ValidUntil is null ||
            (observation.ValidUntil != DateTimeOffset.MinValue &&
             observation.ValidUntil != DateTimeOffset.MaxValue &&
             observation.ValidUntil > clock.GetUtcNow())) &&
        !string.IsNullOrWhiteSpace(observation.Checkpoint) &&
        observation.Checkpoint.Length <= 160 &&
        !observation.Checkpoint.Any(char.IsControl);
}
