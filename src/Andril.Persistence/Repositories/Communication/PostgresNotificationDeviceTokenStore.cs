using System.Security.Cryptography;
using System.Text;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Communication;

/// <summary>
/// Persisted PostgreSQL device-token lifecycle and ownership verification store (<c>B04-T23</c>).
/// Stores only SHA-256 hashes of provider push tokens in <c>andril_notifications.device_tokens</c>
/// and checks scope/account ownership atomically via <c>SECURITY DEFINER</c> helpers.
/// Never echoes raw tokens in diagnostics or exceptions.
/// </summary>
public sealed class PostgresNotificationDeviceTokenStore(
    NotificationsDbContext db,
    TimeProvider? clock = null)
    : INotificationDeviceTokenLifecycle, INotificationDeviceRegistrationAccessReader
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<bool> RegisterOrRotateAsync(
        Guid authenticatedAccountId,
        NotificationModuleScope authorizedScope,
        Guid deviceRegistrationId,
        string providerToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(authorizedScope);

        var moduleKey = ToModuleKey(authorizedScope.Module);
        if (authenticatedAccountId == Guid.Empty
            || deviceRegistrationId == Guid.Empty
            || authorizedScope.RecipientModuleProfileId == Guid.Empty
            || moduleKey is null
            || string.IsNullOrWhiteSpace(providerToken)
            || providerToken.Length > 4096)
        {
            return false;
        }

        var tokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(providerToken.Trim())));
        var now = _clock.GetUtcNow().ToUniversalTime();

        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_notifications.register_device_token(
                {authenticatedAccountId},
                {moduleKey},
                {authorizedScope.RecipientModuleProfileId},
                {deviceRegistrationId},
                {tokenHash},
                {now}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public async Task<bool> RevokeAsync(
        Guid authenticatedAccountId,
        NotificationModuleScope authorizedScope,
        Guid deviceRegistrationId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(authorizedScope);

        var moduleKey = ToModuleKey(authorizedScope.Module);
        if (authenticatedAccountId == Guid.Empty
            || deviceRegistrationId == Guid.Empty
            || authorizedScope.RecipientModuleProfileId == Guid.Empty
            || moduleKey is null)
        {
            return false;
        }

        var now = _clock.GetUtcNow().ToUniversalTime();
        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_notifications.revoke_device_token(
                {authenticatedAccountId},
                {moduleKey},
                {authorizedScope.RecipientModuleProfileId},
                {deviceRegistrationId},
                {now}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public async Task<bool> IsAuthorizedActiveRegistrationAsync(
        Guid authenticatedAccountId,
        NotificationPushRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);

        var moduleKey = ToModuleKey(request.RecipientScope.Module);
        if (authenticatedAccountId == Guid.Empty
            || request.DeviceRegistrationId == Guid.Empty
            || request.RecipientScope.RecipientModuleProfileId == Guid.Empty
            || moduleKey is null)
        {
            return false;
        }

        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_notifications.is_active_device_registration(
                {authenticatedAccountId},
                {moduleKey},
                {request.RecipientScope.RecipientModuleProfileId},
                {request.DeviceRegistrationId}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    private static string? ToModuleKey(NotificationModule module) => module switch
    {
        NotificationModule.Learning => "learning",
        NotificationModule.Hobbies => "hobbies",
        NotificationModule.Social => "social",
        _ => null
    };
}
