
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Communication.Services;
using Andril.Persistence.Repositories.Communication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

/// <summary>
/// Registers the safe notification API foundation.
///
/// Default configuration uses fail-closed deny-all dependencies.
/// PostgreSQL notification persistence can be opted into via UsePostgresNotificationRepository.
/// </summary>
public static class NotificationServiceCollectionExtensions
{
    public static IServiceCollection AddNotifications(
        this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<
            INotificationRecipientAccessReader,
            DenyAllNotificationRecipientAccessReader>();

        services.TryAddScoped<
            INotificationRepository,
            DenyAllNotificationRepository>();

        services.TryAddScoped<
            NotificationApplicationService>();

        return services;
    }

    /// <summary>
    /// Opt-in registration replacing the default deny-all notification repository
    /// with the PostgreSQL-backed implementation when explicitly authorized.
    /// </summary>
    public static IServiceCollection UsePostgresNotificationRepository(
        this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.RemoveAll<INotificationRepository>();
        services.AddScoped<INotificationRepository, PostgresNotificationRepository>();

        return services;
    }
}
