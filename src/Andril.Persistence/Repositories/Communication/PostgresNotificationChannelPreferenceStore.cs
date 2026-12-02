using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Communication;

/// <summary>Explicit, durable per-module preferences; missing choices never authorize delivery.</summary>
public sealed class PostgresNotificationChannelPreferenceStore(NotificationsDbContext db)
    : INotificationChannelPreferenceReader, INotificationChannelPreferenceWriter
{
    public async Task<NotificationChannelPreferences?> GetForScopeAsync(
        NotificationModuleScope authorizedScope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorizedScope);
        cancellationToken.ThrowIfCancellationRequested();
        var module = ModuleKey(authorizedScope.Module);
        var row = await db.Database.SqlQuery<PreferenceRow>($"""
            SELECT in_app_enabled AS "InAppEnabled", push_enabled AS "PushEnabled",
                email_enabled AS "EmailEnabled"
            FROM andril_notifications.read_channel_preferences(
                {module}, {authorizedScope.RecipientModuleProfileId})
            """).SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : new NotificationChannelPreferences(
            authorizedScope, row.InAppEnabled, row.PushEnabled, row.EmailEnabled);
    }

    public async Task<bool> SetAsync(
        Guid authenticatedAccountId,
        NotificationModuleScope authorizedScope,
        bool inAppEnabled,
        bool pushEnabled,
        bool emailEnabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorizedScope);
        cancellationToken.ThrowIfCancellationRequested();
        if (authenticatedAccountId == Guid.Empty) return false;
        var module = ModuleKey(authorizedScope.Module);
        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_notifications.set_channel_preferences(
                {authenticatedAccountId}, {module}, {authorizedScope.RecipientModuleProfileId},
                {inAppEnabled}, {pushEnabled}, {emailEnabled}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    private static string ModuleKey(NotificationModule module) => module switch
    {
        NotificationModule.Learning => "learning",
        NotificationModule.Hobbies => "hobbies",
        NotificationModule.Social => "social",
        _ => throw new ArgumentOutOfRangeException(nameof(module))
    };

    private sealed record PreferenceRow(bool InAppEnabled, bool PushEnabled, bool EmailEnabled);
}
