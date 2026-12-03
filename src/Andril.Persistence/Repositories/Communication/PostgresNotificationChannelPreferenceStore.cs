using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.Persistence.Repositories.Communication;

/// <summary>
/// Persisted PostgreSQL channel preference store (`B05-T13`) using `SECURITY DEFINER`
/// helpers over `andril_notifications.channel_preferences`.
/// </summary>
public sealed class PostgresNotificationChannelPreferenceStore(
    NotificationsDbContext db,
    TimeProvider? clock = null) : INotificationChannelPreferenceReader, INotificationChannelPreferenceWriter
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<NotificationChannelPreferences?> GetForScopeAsync(
        NotificationModuleScope authorizedScope,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(authorizedScope);

        var moduleKey = ToModuleKey(authorizedScope.Module);
        if (moduleKey is null || authorizedScope.RecipientModuleProfileId == Guid.Empty)
            return null;

        var row = await db.Database.SqlQuery<PreferenceRow>($"""
            SELECT in_app_enabled AS "InAppEnabled",
                   push_enabled AS "PushEnabled",
                   email_enabled AS "EmailEnabled"
            FROM andril_notifications.read_channel_preferences(
                {authorizedScope.RecipientModuleProfileId},
                {moduleKey})
            """).SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : new NotificationChannelPreferences(authorizedScope, row.InAppEnabled, row.PushEnabled, row.EmailEnabled);
    }

    public Task<bool> SetAsync(
        Guid authenticatedAccountId,
        NotificationModuleScope authorizedScope,
        bool inAppEnabled,
        bool pushEnabled,
        bool emailEnabled,
        CancellationToken cancellationToken = default) =>
        UpsertPreferencesAsync(authenticatedAccountId, authorizedScope, inAppEnabled, pushEnabled, emailEnabled, cancellationToken);

    public async Task<bool> UpsertPreferencesAsync(
        Guid authenticatedAccountId,
        NotificationModuleScope authorizedScope,
        bool inAppEnabled,
        bool pushEnabled,
        bool emailEnabled,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(authorizedScope);

        var moduleKey = ToModuleKey(authorizedScope.Module);
        if (moduleKey is null || authenticatedAccountId == Guid.Empty || authorizedScope.RecipientModuleProfileId == Guid.Empty)
            return false;

        var now = _clock.GetUtcNow().ToUniversalTime();
        return await db.Database.SqlQuery<bool>($"""
            SELECT andril_notifications.upsert_channel_preferences(
                {authenticatedAccountId},
                {authorizedScope.RecipientModuleProfileId},
                {moduleKey},
                {inAppEnabled},
                {pushEnabled},
                {emailEnabled},
                {now}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    private static string? ToModuleKey(NotificationModule module) => module switch
    {
        NotificationModule.Learning => "learning",
        NotificationModule.Hobbies => "hobbies",
        NotificationModule.Social => "social",
        _ => null
    };

    private sealed record PreferenceRow(bool InAppEnabled, bool PushEnabled, bool EmailEnabled);
}

/// <summary>
/// Server-internal domain notification producer (`B05-T13`) verifying recipient active module scope,
/// evaluating channel preferences, and persisting non-sensitive notifications cleanly.
/// </summary>
public sealed class PostgresNotificationEventPublisher(
    INotificationRecipientAccessReader recipientAccess,
    INotificationRepository repository,
    INotificationChannelPreferenceReader preferences,
    TimeProvider? clock = null) : INotificationEventPublisher
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<NotificationEntry?> PublishAsync(
        Guid recipientAccountId,
        NotificationModule module,
        string type,
        string title,
        string? preview = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (recipientAccountId == Guid.Empty ||
            !Enum.IsDefined(module) ||
            string.IsNullOrWhiteSpace(type) ||
            string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var scope = await recipientAccess.ResolveOwnedActiveScopeAsync(recipientAccountId, module, cancellationToken);
        if (scope is null)
            return null;

        var prefs = await preferences.GetForScopeAsync(scope, cancellationToken);
        if (prefs is not null &&
            NotificationChannelPreferencePolicy.Evaluate(scope, prefs, NotificationDeliveryChannel.InApp) !=
            NotificationPreferenceDecision.Allowed)
        {
            return null;
        }

        var now = _clock.GetUtcNow().ToUniversalTime();
        var entry = new NotificationEntry(
            Guid.NewGuid(),
            scope,
            type.Trim(),
            title.Trim(),
            string.IsNullOrWhiteSpace(preview) ? null : preview.Trim(),
            now);

        await repository.AddAsync(entry, cancellationToken);
        return entry;
    }
}
