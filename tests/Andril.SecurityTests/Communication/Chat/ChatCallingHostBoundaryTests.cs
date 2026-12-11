using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Andril.API.Controllers.Common;
using Andril.Common.Accounts;
using Andril.Communication.Chat;
using Andril.Communication.DTOs;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Communication.Services;
using Andril.SecurityTests.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Andril.SecurityTests.Communication.Chat;

/// <summary>
/// A02 acceptance against the real Program. No communication grants, repositories,
/// providers, authentication schemes or routes are added by this fixture.
/// Signed-identity requests reuse the existing asymmetric JWT test infrastructure.
/// </summary>
public sealed class ChatCallingHostBoundaryTests
{
    private static readonly Guid Resource = Guid.Parse("10000000-0000-4000-8000-000000000002");
    private static readonly Guid OtherSubject = Guid.Parse("10000000-0000-4000-8000-000000000003");
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    [InlineData("ChatRealtimeDevelopment")]
    public async Task ActualProgram_HasNoDevelopmentTransportOrGrantingRegistrations(string environment)
    {
        using var factory = new DefaultHostFactory(environment);
        using var client = factory.CreateClient();
        using var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(environment, factory.Services.GetRequiredService<IHostEnvironment>().EnvironmentName);

        // Check every endpoint's metadata as well as known paths: moving the
        // existing hub/handler to a different URL must not hide an activation.
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        Assert.DoesNotContain(endpoints, IsDevelopmentEndpoint);

        var notificationRoutes = endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?
                .ControllerTypeInfo.AsType() == typeof(NotificationsController)).ToArray();
        Assert.Equal(3, notificationRoutes.Length);
        foreach (var endpoint in notificationRoutes)
        {
            Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());
            Assert.Null(endpoint.Metadata.GetMetadata<IAllowAnonymous>());
        }

        // API Explorer is the host's input to OpenAPI, not a source-text scan.
        var descriptions = factory.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(group => group.Items).ToArray();
        Assert.DoesNotContain(descriptions, description =>
            IsDevelopmentPath(description.RelativePath) ||
            (description.ActionDescriptor is ControllerActionDescriptor action && UsesDevelopmentHandler(action.MethodInfo)));
        Assert.Equal(new[]
        {
            "GET api/v1/notifications/{module}",
            "GET api/v1/notifications/{module}/{notificationId}",
            "PATCH api/v1/notifications/{module}/{notificationId}/read"
        }, descriptions.Where(description => description.ActionDescriptor is ControllerActionDescriptor action &&
                action.ControllerTypeInfo.AsType() == typeof(NotificationsController))
            .Select(description => $"{description.HttpMethod} {description.RelativePath}")
            .Order(StringComparer.Ordinal).ToArray());

        Assert.DoesNotContain(factory.Descriptors, descriptor => UsesDevelopmentType(descriptor.ServiceType) ||
            UsesDevelopmentType(descriptor.IsKeyedService ? descriptor.KeyedImplementationType : descriptor.ImplementationType));
        using var scope = factory.Services.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<IChatAccessAuthorizer>());
        var registered = scope.ServiceProvider.GetRequiredService<IServiceProviderIsService>();
        foreach (var type in new[]
        {
            typeof(NotificationPushOrchestrationService), typeof(INotificationPushSender),
            typeof(INotificationDeviceRegistrationAccessReader), typeof(INotificationDeviceTokenLifecycle),
            typeof(INotificationChannelPreferenceReader)
        })
            Assert.False(registered.IsService(type), $"Unexpected active service: {type.Name}");

        Assert.IsType<DenyAllNotificationRecipientAccessReader>(
            Assert.Single(scope.ServiceProvider.GetServices<INotificationRecipientAccessReader>()));
        Assert.IsType<DenyAllNotificationRepository>(
            Assert.Single(scope.ServiceProvider.GetServices<INotificationRepository>()));
    }

    [Fact]
    public async Task MissingAuthority_CannotBeReplacedByReusingIdsAcrossModules()
    {
        using var factory = new DefaultHostFactory(Environments.Production);
        using var scope = factory.Services.CreateScope();
        var recipient = scope.ServiceProvider.GetRequiredService<INotificationRecipientAccessReader>();
        var notifications = scope.ServiceProvider.GetRequiredService<NotificationApplicationService>();
        // Explicit standalone fallback, not a newly registered production service.
        IChatAccessAuthorizer fallback = new DenyAllChatAccessAuthorizer();
        foreach (var module in Enum.GetValues<ChatModule>())
        {
            Assert.Null(await fallback.AuthorizeConversationAsync(module, Resource));
            foreach (var operation in Enum.GetValues<ChatOperation>())
                Assert.Equal(ChatAuthorizationOutcome.Unavailable, await fallback.AuthorizeAsync(
                    new(operation, module, operation == ChatOperation.ListConversations ? null : Resource)));

            var notificationModule = (NotificationModule)(int)module;
            Assert.Null(await recipient.ResolveOwnedActiveScopeAsync(Resource, notificationModule));
            Assert.Empty(await notifications.ListLatestAsync(Resource, notificationModule, 20));
            Assert.Null(await notifications.FindAsync(Resource, notificationModule, Resource));
            Assert.False(await notifications.TryMarkReadAsync(Resource, notificationModule, Resource,
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("signature")]
    [InlineData("expired")]
    [InlineData("missing-subject")]
    [InlineData("anonymous")]
    [InlineData("service-role")]
    [InlineData("valid")]
    [InlineData("other-subject")]
    [InlineData("untrusted-profile-claims")]
    public async Task ProductionRequests_DoNotExposeDevelopmentRoutesForAnyIdentityOrModule(string identity)
    {
        using var authentication = new AuthenticationFactory();
        var accounts = new RejectAccountReads();
        using var factory = authentication.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(Environments.Production);
            ConfigureIsolatedSettings(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                // The real AccountService otherwise cannot be constructed without
                // database options. A fail-only repository lets the controller's
                // confirmed-identity gate run and proves it performs zero reads.
                services.Replace(ServiceDescriptor.Singleton<IAccountRepository>(accounts));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
        });
        var authenticated = identity is "valid" or "other-subject" or "untrusted-profile-claims";
        var subject = identity == "other-subject" ? OtherSubject : AuthenticationFactory.Subject;
        var token = identity switch
        {
            "missing" => null,
            "valid" or "other-subject" => authentication.Token(subject: subject),
            "untrusted-profile-claims" => authentication.Token(extraClaims:
            [new Claim("module", "social"), new Claim("account_id", Resource.ToString()),
                new Claim("profile_id", Resource.ToString()), new Claim("isMatched", "true")]),
            _ => authentication.Token(identity)
        };
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Positive identity control proves 404 below is not a bad-token result.
        // auth-test exists only in the already-established authentication fixture.
        using var identityResponse = await client.GetAsync("/auth-test/identity");
        Assert.Equal(authenticated ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, identityResponse.StatusCode);
        if (authenticated) Assert.Equal(subject, await identityResponse.Content.ReadFromJsonAsync<Guid>());

        Assert.DoesNotContain(factory.Services.GetRequiredService<EndpointDataSource>().Endpoints, IsDevelopmentEndpoint);
        foreach (var module in new[] { "learning", "hobbies", "social" })
        {
            // These are actual fixture paths and explicit absence probes, not
            // newly specified production APIs. No SDK or provider is invoked.
            (string Method, string Path)[] requests =
            [
                ("GET", $"/__test/chat/v1/{module}/conversations"),
                ("POST", $"/__test/chat/v1/{module}/conversations/{Resource}/messages"),
                ("GET", $"/__development/chat?module={module}"),
                ("POST", $"/__development/chat/negotiate?negotiateVersion=1&module={module}"),
                ("POST", $"/api/v1/calls/{module}/{Resource}/credentials"),
                ("POST", "/api/v1/livekit/webhook"),
                ("POST", "/demo/token")
            ];
            foreach (var (method, path) in requests)
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path);
                if (method == "POST") request.Content = JsonContent.Create(new { module, conversationId = Resource });
                using var response = await client.SendAsync(request);
                // The existing fallback policy challenges anonymous/invalid
                // identities even on unknown paths. A valid bearer reaches 404.
                Assert.Equal(authenticated ? HttpStatusCode.NotFound : HttpStatusCode.Unauthorized, response.StatusCode);
                Assert.Null(response.Headers.Location);
            }

            if (!authenticated || identity == "other-subject")
            {
                using var notification = await client.GetAsync($"/api/v1/notifications/{module}");
                Assert.Equal(HttpStatusCode.Unauthorized, notification.StatusCode);
            }
        }
        Assert.Equal(0, accounts.Calls);
    }

    [Theory]
    [InlineData("learning")]
    [InlineData("hobbies")]
    [InlineData("social")]
    public async Task ProductionRequests_UnconfirmedCallerOnNotifications_DeniesWith403AndZeroAccountReads(string module)
    {
        using var authentication = new AuthenticationFactory(identityHandler: new UnconfirmedNotificationHandler());
        var accounts = new RejectAccountReads();
        using var factory = authentication.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(Environments.Production);
            ConfigureIsolatedSettings(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.Replace(ServiceDescriptor.Singleton<IAccountRepository>(accounts));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication.Token());

        using var notification = await client.GetAsync($"/api/v1/notifications/{module}");
        Assert.Equal(HttpStatusCode.Forbidden, notification.StatusCode);
        Assert.Equal("no-store", notification.Headers.CacheControl?.ToString());
        Assert.Equal(0, accounts.Calls);
    }

    [Theory]
    [InlineData("message")]
    [InlineData("revoked")]
    [InlineData("call-signal")]
    [InlineData("call-view")]
    [InlineData("notification")]
    public void V1SerializedMetadata_DoesNotAcquirePrivateActorOrCredentialFields(string contract)
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        object value;
        string[] expected;
        switch (contract)
        {
            case "message":
                value = Record("Chat.Development.Realtime.ChatMessageCreatedEvent", 1, Resource, ChatModule.Social, Resource, Resource, now);
                expected = ["version", "eventId", "module", "conversationId", "messageId", "createdAtUtc"];
                break;
            case "revoked":
                value = Record("Chat.Development.Realtime.ChatConversationAccessRevokedEvent", 1, ChatModule.Social, Resource);
                expected = ["version", "module", "conversationId"];
                break;
            case "call-signal":
                value = Record("Calls.Development.CallSignal", 1, "opaque-event", Resource, ChatModule.Social, Resource,
                    CallEnum("CallStatus", "Ringing"), 1L, CallEnum("CallSignalKind", "IncomingCall"), now);
                expected = ["version", "eventId", "callId", "module", "conversationId", "status", "stateVersion", "kind", "createdAtUtc"];
                break;
            case "call-view":
                value = Record("Calls.Development.CallView", Resource, ChatModule.Social, Resource,
                    CallEnum("CallType", "Audio"), CallEnum("CallStatus", "Ringing"), 1L, now, now, false, true);
                expected = ["callId", "module", "conversationId", "type", "status", "version", "createdAtUtc", "updatedAtUtc", "cleanupPending", "signalingPending"];
                break;
            default:
                value = new NotificationListItemDto(Resource, "message", "New message", null, now, null);
                expected = ["id", "type", "title", "preview", "createdAtUtc", "readAtUtc", "isRead"];
                break;
        }
        var json = JsonSerializer.SerializeToElement(value, value.GetType(), WireJson);
        Assert.Equal(expected.Order(StringComparer.Ordinal), json.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        if (contract != "notification") Assert.Equal(3, json.GetProperty("module").GetInt32());
        if (contract is "message" or "revoked" or "call-signal") Assert.Equal(1, json.GetProperty("version").GetInt32());
        if (contract == "call-signal")
        {
            Assert.Equal(1, json.GetProperty("status").GetInt32());
            Assert.Equal(0, json.GetProperty("kind").GetInt32());
        }
    }

    [Fact]
    public void ParticipantCredential_DiagnosticsDoNotSerializeTheCredential()
    {
        var value = Record("Calls.Development.CallCredential", new Uri("wss://rtc.example.invalid"),
            "opaque-room", "opaque-participant", "SYNTHETIC_RTC_CREDENTIAL",
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal("CallCredential", value.ToString());
    }

    private static object Record(string name, params object[] arguments) =>
        Activator.CreateInstance(typeof(IChatAccessAuthorizer).Assembly.GetType("Andril.Communication." + name, throwOnError: true)!, arguments)!;

    private static object CallEnum(string name, string value) => Enum.Parse(
        typeof(IChatAccessAuthorizer).Assembly.GetType("Andril.Communication.Calls.Development." + name, throwOnError: true)!, value);

    private static bool UsesDevelopmentType(Type? type) => type is not null &&
        (type.Namespace?.StartsWith("Andril.API.Development", StringComparison.Ordinal) == true ||
         type.Namespace?.StartsWith("Andril.Communication.Chat", StringComparison.Ordinal) == true ||
         type.Namespace?.StartsWith("Andril.Communication.Calls", StringComparison.Ordinal) == true ||
         type == typeof(IChatAccessAuthorizer) ||
         type.FullName == "Andril.Communication.Interfaces.IChatConversationAccessEvidenceReader" ||
         (type.HasElementType && UsesDevelopmentType(type.GetElementType())) ||
         (type.IsGenericType && type.GetGenericArguments().Any(UsesDevelopmentType)));

    private static bool UsesDevelopmentHandler(MethodInfo method) => UsesDevelopmentType(method.DeclaringType) ||
        UsesDevelopmentType(method.ReturnType) || method.GetParameters().Any(parameter => UsesDevelopmentType(parameter.ParameterType));

    private static bool IsDevelopmentEndpoint(Microsoft.AspNetCore.Http.Endpoint endpoint) =>
        (endpoint is RouteEndpoint route && IsDevelopmentPath(route.RoutePattern.RawText)) ||
        UsesDevelopmentType(endpoint.Metadata.GetMetadata<HubMetadata>()?.HubType) ||
        (endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action &&
            (UsesDevelopmentHandler(action.MethodInfo) || action.ControllerTypeInfo.DeclaredConstructors.Any(constructor =>
                constructor.GetParameters().Any(parameter => UsesDevelopmentType(parameter.ParameterType))))) ||
        (endpoint.Metadata.GetMetadata<MethodInfo>() is { } handler && UsesDevelopmentHandler(handler));

    private static bool IsDevelopmentPath(string? path) => path is not null &&
        new[] { "__development", "__test/chat", "demo/token", "api/v1/chat", "api/v1/calls", "api/v1/calling",
            "api/v1/rtc", "api/v1/livekit", "api/v1/communication" }
        .Any(prefix => path.TrimStart('/').Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
            path.TrimStart('/').StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase));

    private static void ConfigureIsolatedSettings(IWebHostBuilder builder) =>
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SupabaseAuth:ProjectUrl"] = "https://andril-test.supabase.co",
            ["SupabaseAuth:SigningAlgorithm"] = "ES256",
            ["SupabaseAuth:Audience"] = "authenticated",
            ["SupabaseIdentity:PublishableKey"] = "sb_publishable_synthetic_test_fixture",
            ["ConnectionStrings:AndrilAccounts"] = "",
            ["ConnectionStrings:FinancialSessionAuthorityWriter"] = "",
            ["ConnectionStrings:FinancialSessionRevisionReader"] = "",
            ["AccountSessions:Enabled"] = "false",
            ["AccountSessions:TrustedRegistration:Enabled"] = "false",
            ["Andril:TeamIntegration:Enabled"] = "false",
            ["Communication:Chat:Enabled"] = "false",
            ["Communication:Calling:Enabled"] = "false",
            ["Communication:LiveStreaming:Enabled"] = "false",
            // Neither the environment name nor this setting may map a transport.
            ["LiveKitSandbox:Enabled"] = "true"
        }));

    private sealed class DefaultHostFactory(string environment) : WebApplicationFactory<Program>
    {
        public IReadOnlyList<ServiceDescriptor> Descriptors { get; private set; } = [];
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("AccountSessions:Enabled", "false");
            builder.UseSetting("AccountSessions:TrustedRegistration:Enabled", "false");
            builder.UseSetting("Andril:TeamIntegration:Enabled", "false");
            builder.UseSetting("Communication:Chat:Enabled", "false");
            builder.UseSetting("Communication:Calling:Enabled", "false");
            builder.UseSetting("Communication:LiveStreaming:Enabled", "false");
            ConfigureIsolatedSettings(builder);
            builder.ConfigureLogging(logging =>
            {
                if (OperatingSystem.IsWindows())
                    logging.AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(static (_, _) => false);
            });
            builder.ConfigureTestServices(services =>
            {
                // Observe Program's communication registrations before adding only
                // a test-local key store. Never add/remove/replace M4 services.
                Descriptors = services.ToArray();
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
            });
            ClientOptions.BaseAddress = new Uri("https://localhost");
            ClientOptions.AllowAutoRedirect = false;
        }
    }

    private sealed class RejectAccountReads : IAccountRepository
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public Task<Account?> FindBySubjectAsync(Guid subject, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("Denied A02 request reached account persistence.");
        }
        public Task<Account> GetOrCreateAsync(Guid subject, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("Denied A02 request attempted account creation.");
        }
    }

    private sealed class UnconfirmedNotificationHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    id = AuthenticationFactory.Subject,
                    aud = "authenticated",
                    role = "authenticated",
                    is_anonymous = false,
                    email = "synthetic@example.test",
                    email_confirmed_at = (string?)null
                })
            });
    }
}
