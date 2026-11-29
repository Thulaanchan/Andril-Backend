
using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;

namespace Andril.Communication.Services;

/// <summary>
/// Coordinates module-scoped push delivery.
/// Requires trusted server-side account identity.
/// </summary>
public sealed class NotificationPushOrchestrationService
{
    private readonly INotificationRecipientAccessReader _access;
    private readonly INotificationRepository _repository;
    private readonly INotificationChannelPreferenceReader _preferences;
    private readonly INotificationDeviceRegistrationAccessReader _devices;
    private readonly INotificationPushSender _sender;

    public NotificationPushOrchestrationService(
        INotificationRecipientAccessReader access,
        INotificationRepository repository,
        INotificationChannelPreferenceReader preferences,
        INotificationDeviceRegistrationAccessReader devices,
        INotificationPushSender sender)
    {
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
    }

    public async Task<NotificationPushResult> TrySendAsync(
        Guid authenticatedAccountId,
        NotificationModule module,
        Guid notificationId,
        Guid deviceRegistrationId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (authenticatedAccountId == Guid.Empty ||
            notificationId == Guid.Empty ||
            deviceRegistrationId == Guid.Empty ||
            !Enum.IsDefined(module))
        {
            return Denied();
        }

        var scope = await _access.ResolveOwnedActiveScopeAsync(
            authenticatedAccountId,
            module,
            cancellationToken);

        if (scope is null ||
            scope.Module != module ||
            scope.RecipientModuleProfileId == Guid.Empty)
        {
            return Denied();
        }

        var notification = await _repository.FindAsync(
            scope,
            notificationId,
            cancellationToken);

        if (notification is null ||
            notification.Id != notificationId ||
            notification.RecipientScope != scope)
        {
            return Denied();
        }

        var preferences = await _preferences.GetForScopeAsync(
            scope,
            cancellationToken);

        var preferenceDecision =
            NotificationChannelPreferencePolicy.Evaluate(
                scope,
                preferences,
                NotificationDeliveryChannel.Push);

        if (preferenceDecision !=
            NotificationPreferenceDecision.Allowed)
        {
            return Denied();
        }

        var request = new NotificationPushRequest(
            notificationId,
            scope,
            deviceRegistrationId);

        var authorized =
            await _devices.IsAuthorizedActiveRegistrationAsync(
                authenticatedAccountId,
                request,
                cancellationToken);

        if (!authorized)
        {
            return Denied();
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!await RevalidateDispatchAsync(
                authenticatedAccountId, scope, cancellationToken))
        {
            return Denied();
        }

        // No further asynchronous work between the last evidence read and send.
        // A concurrent revocation can still race this external provider operation;
        // these reads are not an atomic revocation or durable dispatch protocol.
        cancellationToken.ThrowIfCancellationRequested();

        var result = await _sender.SendAsync(
            request,
            cancellationToken);

        return result ?? Denied();
    }

    private async Task<bool> RevalidateDispatchAsync(
        Guid authenticatedAccountId,
        NotificationModuleScope originalScope,
        CancellationToken cancellationToken)
    {
        try
        {
            var currentScope = await _access.ResolveOwnedActiveScopeAsync(
                authenticatedAccountId, originalScope.Module, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            // A new profile in the same module cannot authorize the old request.
            if (currentScope != originalScope)
            {
                return false;
            }

            var currentPreferences = await _preferences.GetForScopeAsync(
                originalScope, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            return NotificationChannelPreferencePolicy.Evaluate(
                originalScope, currentPreferences, NotificationDeliveryChannel.Push)
                == NotificationPreferenceDecision.Allowed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Do not propagate dependency diagnostics through this new boundary.
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Unreadable authority/preferences never permit a provider attempt.
            return false;
        }
    }

    private static NotificationPushResult Denied() =>
        new(NotificationPushOutcome.NotSent);
}
