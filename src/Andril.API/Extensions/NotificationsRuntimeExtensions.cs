using System.Text.Json.Serialization;
using Andril.API.Authentication;
using Andril.API.Integrations.Notifications;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Communication.Services;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Communication;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

/// <summary>
/// Opt-in PostgreSQL Notifications, Preferences, Event Producer, and Device Token runtime
/// (<c>B03-T28</c>, <c>B04-T23</c>, <c>B05-T13</c>).
/// Gated strictly behind <c>Notifications:EnablePersistence = true</c> (<c>false</c> by default).
/// Composes <c>UsePostgresNotificationRepository()</c>, <c>PostgresNotificationRecipientAccessReader</c>,
/// <c>PostgresNotificationChannelPreferenceStore</c>, <c>PostgresNotificationEventPublisher</c>,
/// opt-in <c>PostgresNotificationDeviceTokenStore</c> (<c>Notifications:EnablePushDeviceTokens</c>),
/// and <c>NotificationPushOrchestrationService</c>, keeping FCM/APNs dispatch fail closed (<c>DenyAll</c>)
/// unless explicitly configured.
/// </summary>
public static class NotificationsRuntimeExtensions
{
    private sealed record NotificationsPushRuntimeOptions(bool PushDeviceTokensEnabled);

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

        var deviceTokensEnabled = configuration.GetValue<bool>("Notifications:EnablePushDeviceTokens");

        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpContextAccessor();
        services.TryAddScoped<Andril.Shared.Authentication.ICurrentUser, Andril.API.Authentication.HttpCurrentUser>();
        services.TryAddScoped<Andril.Common.Accounts.Onboarding.IOnboardingIdentity, Andril.API.Authentication.OnboardingIdentity>();
        services.AddDbContext<NotificationsDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications")));

        services.UsePostgresNotificationRepository();
        services.Replace(ServiceDescriptor.Scoped<INotificationRepository>(sp =>
            new PostgresNotificationRepository(sp.GetRequiredService<NotificationsDbContext>())));
        services.Replace(ServiceDescriptor.Scoped<INotificationRecipientAccessReader, PostgresNotificationRecipientAccessReader>());

        services.AddScoped<PostgresNotificationChannelPreferenceStore>();
        services.Replace(ServiceDescriptor.Scoped<INotificationChannelPreferenceReader>(sp =>
            sp.GetRequiredService<PostgresNotificationChannelPreferenceStore>()));
        services.Replace(ServiceDescriptor.Scoped<INotificationChannelPreferenceWriter>(sp =>
            sp.GetRequiredService<PostgresNotificationChannelPreferenceStore>()));
        services.Replace(ServiceDescriptor.Scoped<INotificationEventPublisher, PostgresNotificationEventPublisher>());

        PushProviderConfigurationInspector.AddVerifiedPushHttpClient(services, configuration);
        if (PushProviderConfigurationInspector.Inspect(configuration).AnyConfigured)
        {
            services.TryAddScoped<FcmNotificationPushSender>();
            services.TryAddScoped<ApnsNotificationPushSender>();
            services.Replace(ServiceDescriptor.Scoped<INotificationPushSender, RoutingNotificationPushSender>());
        }
        else
        {
            services.TryAddScoped<INotificationPushSender, DenyAllNotificationPushSender>();
        }

        if (deviceTokensEnabled)
        {
            services.AddScoped<PostgresNotificationDeviceTokenStore>();
            services.Replace(ServiceDescriptor.Scoped<INotificationDeviceTokenLifecycle>(sp =>
                sp.GetRequiredService<PostgresNotificationDeviceTokenStore>()));
            services.Replace(ServiceDescriptor.Scoped<INotificationDeviceRegistrationAccessReader>(sp =>
                sp.GetRequiredService<PostgresNotificationDeviceTokenStore>()));
        }
        else
        {
            services.TryAddScoped<INotificationDeviceTokenLifecycle, DenyAllNotificationDeviceTokenLifecycle>();
            services.TryAddScoped<INotificationDeviceRegistrationAccessReader, DenyAllNotificationDeviceRegistrationAccessReader>();
        }

        services.TryAddScoped<NotificationPushOrchestrationService>();
        services.AddSingleton(new NotificationsPushRuntimeOptions(deviceTokensEnabled));

        return services;
    }

    public static WebApplication MapVerifiedNotificationsRuntime(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var options = app.Services.GetService<NotificationsPushRuntimeOptions>();
        if (options is null)
            return app;

        MapChannelPreferences(app);

        if (!options.PushDeviceTokensEnabled)
            return app;

        var group = app.MapGroup("/api/v1/notifications/{module}/devices")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired())
            .WithTags("Notification Push Devices");

        group.MapPost("/", async (
            string module,
            RegisterDeviceTokenHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            IAccountService accounts,
            INotificationRecipientAccessReader accessReader,
            INotificationDeviceTokenLifecycle lifecycle,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject
                || !currentUser.IsAuthenticated
                || currentUser.UserId != subject
                || !identity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (!TryParseModule(module, out var parsedModule)
                || request is null
                || request.DeviceRegistrationId == Guid.Empty
                || string.IsNullOrWhiteSpace(request.ProviderToken))
            {
                return Results.BadRequest(new { error = "invalid_device_token_request" });
            }

            var account = await accounts.GetMeAsync(cancellationToken);
            if (account is null)
                return Results.Forbid();

            var scope = await accessReader.ResolveOwnedActiveScopeAsync(account.AccountId, parsedModule, cancellationToken);
            if (scope is null)
                return Results.Forbid();

            var registered = await lifecycle.RegisterOrRotateAsync(
                account.AccountId,
                scope,
                request.DeviceRegistrationId,
                request.ProviderToken,
                cancellationToken);

            return registered
                ? Results.Ok(new { deviceRegistrationId = request.DeviceRegistrationId, active = true })
                : Results.Forbid();
        })
            .WithName("NotificationsRegisterDeviceTokenV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapDelete("/{registrationId:guid}", async (
            string module,
            Guid registrationId,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            IAccountService accounts,
            INotificationRecipientAccessReader accessReader,
            INotificationDeviceTokenLifecycle lifecycle,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject
                || !currentUser.IsAuthenticated
                || currentUser.UserId != subject
                || !identity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (!TryParseModule(module, out var parsedModule) || registrationId == Guid.Empty)
                return Results.BadRequest(new { error = "invalid_device_revocation_request" });

            var account = await accounts.GetMeAsync(cancellationToken);
            if (account is null)
                return Results.Forbid();

            var scope = await accessReader.ResolveOwnedActiveScopeAsync(account.AccountId, parsedModule, cancellationToken);
            if (scope is null)
                return Results.Forbid();

            var revoked = await lifecycle.RevokeAsync(account.AccountId, scope, registrationId, cancellationToken);
            return revoked ? Results.NoContent() : Results.NotFound();
        })
            .WithName("NotificationsRevokeDeviceTokenV1")
            .Produces(204)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        return app;
    }

    private static void MapChannelPreferences(WebApplication app)
    {
        var preferences = app.MapGroup("/api/v1/notifications/{module}/preferences")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired())
            .WithTags("Notification Preferences");

        preferences.MapGet("/", async (
            string module,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            IAccountService accounts,
            INotificationRecipientAccessReader accessReader,
            INotificationChannelPreferenceReader reader,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject
                || !currentUser.IsAuthenticated
                || currentUser.UserId != subject
                || !identity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (!TryParseModule(module, out var parsedModule))
                return Results.BadRequest(new { error = "invalid_notification_module" });

            var account = await accounts.GetMeAsync(cancellationToken);
            if (account is null)
                return Results.Forbid();

            var scope = await accessReader.ResolveOwnedActiveScopeAsync(account.AccountId, parsedModule, cancellationToken);
            if (scope is null || scope.Module != parsedModule)
                return Results.Forbid();

            var state = await reader.GetForScopeAsync(scope, cancellationToken);
            if (state is null)
                return Results.NotFound();
            if (state.RecipientScope != scope)
                return Results.Forbid();

            return Results.Ok(new ChannelPreferencesResponse(
                state.InAppEnabled,
                state.PushEnabled,
                state.EmailEnabled));
        })
            .WithName("NotificationsGetChannelPreferencesV1")
            .Produces<ChannelPreferencesResponse>(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404);

        preferences.MapPut("/", async (
            string module,
            SetChannelPreferencesRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            IAccountService accounts,
            INotificationRecipientAccessReader accessReader,
            INotificationChannelPreferenceWriter writer,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject
                || !currentUser.IsAuthenticated
                || currentUser.UserId != subject
                || !identity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (!TryParseModule(module, out var parsedModule)
                || request is null
                || request.InAppEnabled is not { } inApp
                || request.PushEnabled is not { } push
                || request.EmailEnabled is not { } email)
            {
                return Results.BadRequest(new { error = "invalid_notification_preferences" });
            }

            var account = await accounts.GetMeAsync(cancellationToken);
            if (account is null)
                return Results.Forbid();

            var scope = await accessReader.ResolveOwnedActiveScopeAsync(account.AccountId, parsedModule, cancellationToken);
            if (scope is null || scope.Module != parsedModule)
                return Results.Forbid();

            return await writer.SetAsync(account.AccountId, scope, inApp, push, email, cancellationToken)
                ? Results.NoContent()
                : Results.Forbid();
        })
            .WithName("NotificationsSetChannelPreferencesV1")
            .Produces(204)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403);
    }

    private static bool TryParseModule(string? raw, out NotificationModule module)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "learning":
                module = NotificationModule.Learning;
                return true;
            case "hobbies":
                module = NotificationModule.Hobbies;
                return true;
            case "social":
                module = NotificationModule.Social;
                return true;
            default:
                module = default;
                return false;
        }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record RegisterDeviceTokenHttpRequest(
        Guid DeviceRegistrationId,
        string ProviderToken);

    public sealed record ChannelPreferencesResponse(
        bool InAppEnabled,
        bool PushEnabled,
        bool EmailEnabled);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SetChannelPreferencesRequest(
        bool? InAppEnabled,
        bool? PushEnabled,
        bool? EmailEnabled);
}
