using Andril.Communication.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Communication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

/// <summary>
/// Opt-in PostgreSQL Notifications runtime (`B03-T28`).
/// Gated strictly behind `Notifications:EnablePersistence = true` (`false` by default).
/// Composes `UsePostgresNotificationRepository()` and `PostgresNotificationRecipientAccessReader`,
/// while keeping FCM/APNs push sending and device registration strictly fail-closed (`DenyAll`).
/// </summary>
public static class NotificationsRuntimeExtensions
{
    public static IServiceCollection AddVerifiedNotificationsRuntime(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Notifications:EnablePersistence"))
            return services;

        var connectionString = configuration.GetConnectionString("AndrilAccounts");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Notifications persistence requires ConnectionStrings:AndrilAccounts.");

        services.AddDbContext<NotificationsDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications")));

        services.UsePostgresNotificationRepository();
        services.Replace(ServiceDescriptor.Scoped<INotificationRecipientAccessReader, PostgresNotificationRecipientAccessReader>());

        return services;
    }
}
