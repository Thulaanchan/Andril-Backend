using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.Communication.Notifications;

namespace Andril.Communication.Interfaces;

/// <summary>
/// Persists explicit owner notification channel choices for an already authorized private module scope.
/// </summary>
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
