using Andril.Communication.Notifications;

namespace Andril.Communication.Interfaces;

/// <summary>Persists explicit owner choices for an already authorized private module scope.</summary>
public interface INotificationChannelPreferenceWriter
{
    Task<bool> SetAsync(
        Guid authenticatedAccountId,
        NotificationModuleScope authorizedScope,
        bool inAppEnabled,
        bool pushEnabled,
        bool emailEnabled,
        CancellationToken cancellationToken = default);
}
