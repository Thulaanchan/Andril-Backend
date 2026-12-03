using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Andril.API.Integrations.Notifications;

public sealed record PushProviderConfigurationStatus(
    bool FcmConfigured,
    bool ApnsConfigured)
{
    public bool AnyConfigured => FcmConfigured || ApnsConfigured;
}

public static class PushProviderConfigurationInspector
{
    public const string HttpClientName = "PushNotifications";

    public static PushProviderConfigurationStatus Inspect(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var fcm = configuration.GetSection("Notifications:Push:Fcm");
        var fcmConfigured = fcm.GetValue<bool>("Enabled")
            && IsValidHttpsEndpoint(fcm["Endpoint"] ?? "https://fcm.googleapis.com")
            && !string.IsNullOrWhiteSpace(fcm["ProjectId"])
            && !LooksPlaceholder(fcm["ProjectId"]!)
            && IsValidToken(fcm["BearerToken"]);

        var apns = configuration.GetSection("Notifications:Push:Apns");
        var apnsConfigured = apns.GetValue<bool>("Enabled")
            && IsValidHttpsEndpoint(apns["Endpoint"] ?? "https://api.push.apple.com")
            && !string.IsNullOrWhiteSpace(apns["BundleId"])
            && !LooksPlaceholder(apns["BundleId"]!)
            && IsValidToken(apns["BearerToken"]);

        return new PushProviderConfigurationStatus(fcmConfigured, apnsConfigured);
    }

    public static IServiceCollection AddVerifiedPushHttpClient(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var status = Inspect(configuration);
        if (!status.AnyConfigured)
            return services;

        services.AddHttpClient(HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.Clear();
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
        .RedactLoggedHeaders(_ => true)
        .RemoveAllLoggers();

        return services;
    }

    private static bool IsValidHttpsEndpoint(string? raw) =>
        Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var uri)
        && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment)
        && (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || (uri.IsLoopback && uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)));

    private static bool IsValidToken(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Trim().Length >= 12
        && !LooksPlaceholder(value);

    private static bool LooksPlaceholder(string value) =>
        value.Contains("replace", StringComparison.OrdinalIgnoreCase)
        || value.Contains("placeholder", StringComparison.OrdinalIgnoreCase)
        || value.Contains("changeme", StringComparison.OrdinalIgnoreCase)
        || value.Equals("test-key", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Config-gated FCM HTTP v1 push sender (`B05-T13`). Sends opaque notification references without
/// leaking private message bodies, credentials, or device tokens.
/// </summary>
public sealed class FcmNotificationPushSender(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration) : INotificationPushSender
{
    public async Task<NotificationPushResult> SendAsync(
        NotificationPushRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);

        if (!PushProviderConfigurationInspector.Inspect(configuration).FcmConfigured)
            return new NotificationPushResult(NotificationPushOutcome.NotSent);

        var section = configuration.GetSection("Notifications:Push:Fcm");
        var projectId = section["ProjectId"]!.Trim();
        var endpoint = (section["Endpoint"] ?? "https://fcm.googleapis.com").Trim().TrimEnd('/');
        var bearer = section["BearerToken"]!.Trim();

        var targetUri = new Uri($"{endpoint}/v1/projects/{Uri.EscapeDataString(projectId)}/messages:send", UriKind.Absolute);
        var payload = JsonSerializer.Serialize(new
        {
            message = new
            {
                topic = $"reg_{request.DeviceRegistrationId:N}",
                data = new
                {
                    notificationId = request.NotificationId.ToString("D"),
                    module = request.RecipientScope.Module.ToString().ToLowerInvariant()
                }
            }
        });

        return await DispatchPushAsync(httpClientFactory, targetUri, bearer, payload, null, cancellationToken);
    }

    internal static async Task<NotificationPushResult> DispatchPushAsync(
        IHttpClientFactory factory,
        Uri targetUri,
        string bearerToken,
        string jsonPayload,
        string? apnsTopic,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = factory.CreateClient(PushProviderConfigurationInspector.HttpClientName);
            using var msg = new HttpRequestMessage(HttpMethod.Post, targetUri);
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            if (!string.IsNullOrWhiteSpace(apnsTopic))
                msg.Headers.TryAddWithoutValidation("apns-topic", apnsTopic);
            msg.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.IsSuccessStatusCode)
                return new NotificationPushResult(NotificationPushOutcome.ProviderAccepted);

            return response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.Unauthorized
                ? new NotificationPushResult(NotificationPushOutcome.PermanentFailure)
                : new NotificationPushResult(NotificationPushOutcome.TemporaryFailure);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new NotificationPushResult(NotificationPushOutcome.TemporaryFailure);
        }
    }
}

/// <summary>
/// Config-gated APNs HTTP/2 push sender (`B05-T13`).
/// </summary>
public sealed class ApnsNotificationPushSender(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration) : INotificationPushSender
{
    public async Task<NotificationPushResult> SendAsync(
        NotificationPushRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);

        if (!PushProviderConfigurationInspector.Inspect(configuration).ApnsConfigured)
            return new NotificationPushResult(NotificationPushOutcome.NotSent);

        var section = configuration.GetSection("Notifications:Push:Apns");
        var bundleId = section["BundleId"]!.Trim();
        var endpoint = (section["Endpoint"] ?? "https://api.push.apple.com").Trim().TrimEnd('/');
        var bearer = section["BearerToken"]!.Trim();

        var targetUri = new Uri($"{endpoint}/3/device/{request.DeviceRegistrationId:N}", UriKind.Absolute);
        var payload = JsonSerializer.Serialize(new
        {
            aps = new Dictionary<string, object> { ["content-available"] = 1 },
            notificationId = request.NotificationId.ToString("D"),
            module = request.RecipientScope.Module.ToString().ToLowerInvariant()
        });

        return await FcmNotificationPushSender.DispatchPushAsync(httpClientFactory, targetUri, bearer, payload, bundleId, cancellationToken);
    }
}

/// <summary>
/// Routes push sends to configured FCM or APNs transport, failing closed (`NotSent`) otherwise.
/// </summary>
public sealed class RoutingNotificationPushSender(
    FcmNotificationPushSender fcm,
    ApnsNotificationPushSender apns,
    IConfiguration configuration) : INotificationPushSender
{
    public Task<NotificationPushResult> SendAsync(
        NotificationPushRequest request,
        CancellationToken cancellationToken = default)
    {
        var status = PushProviderConfigurationInspector.Inspect(configuration);
        if (status.FcmConfigured)
            return fcm.SendAsync(request, cancellationToken);
        if (status.ApnsConfigured)
            return apns.SendAsync(request, cancellationToken);

        return Task.FromResult(new NotificationPushResult(NotificationPushOutcome.NotSent));
    }
}
