using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.Communication.Notifications;

namespace Andril.Communication.Interfaces;

/// <summary>
/// Server-internal domain event publisher creating module-scoped persisted notifications
/// after verifying recipient standing and channel preferences (`B05-T13`).
/// </summary>
public interface INotificationEventPublisher
{
    Task<NotificationEntry?> PublishAsync(
        Guid recipientAccountId,
        NotificationModule module,
        string type,
        string title,
        string? preview = null,
        CancellationToken cancellationToken = default);
}
