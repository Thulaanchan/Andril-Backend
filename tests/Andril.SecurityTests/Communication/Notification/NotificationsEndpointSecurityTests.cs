
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.API.Authentication;
using Andril.API.Controllers.Common;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.SecurityTests.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Andril.SecurityTests.Communication.Notifications;

public sealed class NotificationsEndpointSecurityTests
{
    private const string NotificationId =
        "11111111-1111-1111-1111-111111111111";

    // SECTION A:
    // Missing and invalid JWT authentication.

    [Theory]
    [InlineData("GET", "/api/v1/notifications/learning", "missing")]
    [InlineData("GET", "/api/v1/notifications/learning", "malformed")]
    [InlineData("GET", "/api/v1/notifications/learning", "invalid-signature")]
    [InlineData("GET", "/api/v1/notifications/hobbies", "missing")]
    [InlineData("GET", "/api/v1/notifications/hobbies", "malformed")]
    [InlineData("GET", "/api/v1/notifications/hobbies", "invalid-signature")]
    [InlineData("GET", "/api/v1/notifications/social", "missing")]
    [InlineData("GET", "/api/v1/notifications/social", "malformed")]
    [InlineData("GET", "/api/v1/notifications/social", "invalid-signature")]
    public async Task List_RejectsMissingAndInvalidAuthentication(
        string method,
        string path,
        string tokenCase)
    {
        await AssertUnauthorizedAsync(method, path, tokenCase);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("invalid-signature")]
    public async Task Details_RejectsMissingAndInvalidAuthentication(
        string tokenCase)
    {
        await AssertUnauthorizedAsync(
            "GET",
            $"/api/v1/notifications/learning/{NotificationId}",
            tokenCase);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("invalid-signature")]
    public async Task MarkRead_RejectsMissingAndInvalidAuthentication(
        string tokenCase)
    {
        await AssertUnauthorizedAsync(
            "PATCH",
            $"/api/v1/notifications/learning/{NotificationId}/read",
            tokenCase);
    }

    private static async Task AssertUnauthorizedAsync(
        string method,
        string path,
        string tokenCase)
    {
        using var factory = new AuthenticationFactory();
        using var client = factory.CreateClient();

        string? token = tokenCase switch
        {
            "missing" => null,
            "malformed" => "not-a-jwt",
            "invalid-signature" => factory.Token("signature"),
            _ => throw new ArgumentOutOfRangeException(
                nameof(tokenCase))
        };

        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", token);
        }

        using var request = new HttpRequestMessage(
            new HttpMethod(method),
            path);

        using var response = await client.SendAsync(request);

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            response.StatusCode);
    }

    // SECTION B:
    // Fail-closed behavior for unconfirmed identity and verified binding for confirmed users.

    [Theory]
    [InlineData("learning")]
    [InlineData("hobbies")]
    [InlineData("social")]
    public async Task MissingConfirmedIdentityScope_ShouldDenyBeforeAccountRead(
        string module)
    {
        var fakeAccounts = new FakeAccountService();

        using var baseFactory = new AuthenticationFactory(identityHandler: new UnconfirmedUserHandler());

        using var factory = baseFactory.WithWebHostBuilder(
            builder => builder.ConfigureTestServices(
                services =>
                {
                    services.Replace(
                        ServiceDescriptor.Scoped<IAccountService>(
                            _ => fakeAccounts));
                }));

        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                baseFactory.Token());

        using var response = await client.GetAsync(
            $"/api/v1/notifications/{module}");

        Assert.Equal(
            HttpStatusCode.Forbidden,
            response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

        // Account data must not be read
        // when email confirmation middleware rejects the caller.
        Assert.Equal(0, fakeAccounts.Calls);
    }

    [Theory]
    [InlineData("learning")]
    [InlineData("hobbies")]
    [InlineData("social")]
    public async Task Details_MissingConfirmedIdentityScope_ShouldDenyBeforeProtectedOperations(
        string module)
    {
        await AssertMissingConfirmedIdentityAsync("GET", module);
    }

    [Theory]
    [InlineData("learning")]
    [InlineData("hobbies")]
    [InlineData("social")]
    public async Task MarkRead_MissingConfirmedIdentityScope_ShouldDenyWithoutReadStateMutation(
        string module)
    {
        await AssertMissingConfirmedIdentityAsync("PATCH", module);
    }

    [Theory]
    [InlineData("learning")]
    [InlineData("hobbies")]
    [InlineData("social")]
    public async Task ConfirmedIdentityScope_NotificationRoute_BindsConfirmedFeatureBeforeController(
        string module)
    {
        var accounts = new FakeAccountService();
        var operations = new NotificationOperationProbe(module);
        var identity = new NotificationIdentityProbe(expectConfirmed: true);
        using var baseFactory = new AuthenticationFactory();
        using var factory = baseFactory.WithWebHostBuilder(
            builder => builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Scoped<IAccountService>(_ => accounts));
                services.Replace(ServiceDescriptor.Scoped<INotificationRecipientAccessReader>(_ => operations));
                services.Replace(ServiceDescriptor.Scoped<INotificationRepository>(_ => operations));
                services.Configure<MvcOptions>(options => options.Filters.Add(identity));
            }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", baseFactory.Token());

        using var response = await client.GetAsync($"/api/v1/notifications/{module}");

        Assert.Equal(1, identity.Calls);
        Assert.True(accounts.Calls >= 1);
        Assert.Equal(0, operations.AccessCalls);
        Assert.Equal(0, operations.RepositoryCalls);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/notifications/learning")]
    [InlineData("/api/v1/economy/wallet")]
    [InlineData("/api/v1/hobbies/gallery")]
    [InlineData("/api/v1/admin/grants")]
    [InlineData("/api/learning/home")]
    [InlineData("/api/v1/ai/safety")]
    public async Task ExpandedIdentityProtectedRoutes_UnconfirmedCaller_Returns403NoStore(string path)
    {
        using var factory = new AuthenticationFactory(identityHandler: new UnconfirmedUserHandler());
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token());

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task ConfirmedMiddleware_EnforcesPostAwaitJwtExpiryAndProviderSessionState()
    {
        var sessionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var verifier = new AdvancingClockVerifier();
        var clock = new MutableTimeProvider(now);
        verifier.Clock = clock;
        var sessionReader = new ConfigurableSessionReader();

        using var baseFactory = new AuthenticationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton(typeof(TimeProvider), clock));
            services.Replace(ServiceDescriptor.Scoped<ISupabaseUserVerifier>(_ => verifier));
            services.AddSingleton<IProviderCurrentSessionReader>(sessionReader);
        }));

        using var client = factory.CreateClient();

        // 1. Missing session_id when IProviderCurrentSessionReader is active -> 401
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", baseFactory.Token());
        using (var missingSession = await client.GetAsync("/api/v1/notifications/learning"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, missingSession.StatusCode);
            Assert.Equal("no-store", missingSession.Headers.CacheControl?.ToString());
        }

        // 2. Revoked provider session -> 401
        sessionReader.Next = new ProviderCurrentSession(AuthenticationFactory.Subject, sessionId, false, now.AddMinutes(5), "revoked");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            baseFactory.Token(extraClaims: [new Claim("session_id", sessionId.ToString())]));
        using (var revoked = await client.GetAsync("/api/v1/notifications/learning"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
            Assert.Equal("no-store", revoked.Headers.CacheControl?.ToString());
        }

        // 3. Provider session contract failure -> 503
        sessionReader.ThrowContractError = true;
        using (var unavailable = await client.GetAsync("/api/v1/notifications/learning"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
            Assert.Equal("no-store", unavailable.Headers.CacheControl?.ToString());
        }
        sessionReader.ThrowContractError = false;

        // 4. Token expires while awaiting upstream verification -> 401
        sessionReader.Next = new ProviderCurrentSession(AuthenticationFactory.Subject, sessionId, true, now.AddMinutes(20), "active");
        verifier.AdvanceBy = TimeSpan.FromMinutes(15);
        using (var expiredDuringAwait = await client.GetAsync("/api/v1/notifications/learning"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, expiredDuringAwait.StatusCode);
            Assert.Equal("no-store", expiredDuringAwait.Headers.CacheControl?.ToString());
        }
    }

    [Fact]
    public async Task ConfirmedMiddleware_RejectsRevokedOwnedSessionWith401()
    {
        var sessionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var verifier = new AdvancingClockVerifier();
        var clock = new MutableTimeProvider(now);
        verifier.Clock = clock;
        var sessionReader = new ConfigurableSessionReader
        {
            Next = new ProviderCurrentSession(AuthenticationFactory.Subject, sessionId, true, now.AddMinutes(20), "active")
        };
        var ownedSessionReader = new ConfigurableOwnedSessionStatusReader();
        var operations = new NotificationOperationProbe("learning");

        using var baseFactory = new AuthenticationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton(typeof(TimeProvider), clock));
            services.Replace(ServiceDescriptor.Scoped<ISupabaseUserVerifier>(_ => verifier));
            services.Replace(ServiceDescriptor.Scoped<IAccountService>(_ => new FakeAccountService()));
            services.Replace(ServiceDescriptor.Scoped<INotificationRecipientAccessReader>(_ => operations));
            services.Replace(ServiceDescriptor.Scoped<INotificationRepository>(_ => operations));
            services.AddSingleton<IProviderCurrentSessionReader>(sessionReader);
            services.AddSingleton<IOwnedSessionStatusReader>(ownedSessionReader);
        }));

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            baseFactory.Token(extraClaims: [new Claim("session_id", sessionId.ToString())]));

        // 1. Unsynchronized (null) or active (true) owned session -> allowed past middleware (controller returns 404 for FakeAccountService)
        ownedSessionReader.Active = null;
        using (var unsynced = await client.GetAsync("/api/v1/notifications/learning"))
        {
            Assert.Equal(HttpStatusCode.NotFound, unsynced.StatusCode);
        }

        ownedSessionReader.Active = true;
        using (var active = await client.GetAsync("/api/v1/notifications/learning"))
        {
            Assert.Equal(HttpStatusCode.NotFound, active.StatusCode);
        }

        // 2. Revoked owned session (false) -> 401 with no-store
        ownedSessionReader.Active = false;
        using (var revoked = await client.GetAsync("/api/v1/notifications/learning"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
            Assert.Equal("no-store", revoked.Headers.CacheControl?.ToString());
        }

        // 3. Owned session authority failure -> 503 with no-store
        ownedSessionReader.ThrowUnavailable = true;
        using (var unavailable = await client.GetAsync("/api/v1/notifications/learning"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
            Assert.Equal("no-store", unavailable.Headers.CacheControl?.ToString());
        }
    }

    private static async Task AssertMissingConfirmedIdentityAsync(
        string method,
        string module)
    {
        var accounts = new FakeAccountService();
        var operations = new NotificationOperationProbe(module);
        var identity = new NotificationIdentityProbe(expectConfirmed: false);
        using var baseFactory = new AuthenticationFactory(identityHandler: new UnconfirmedUserHandler());
        using var factory = baseFactory.WithWebHostBuilder(
            builder => builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Scoped<IAccountService>(_ => accounts));
                services.Replace(ServiceDescriptor.Scoped<INotificationRecipientAccessReader>(_ => operations));
                services.Replace(ServiceDescriptor.Scoped<INotificationRepository>(_ => operations));
                services.Configure<MvcOptions>(options => options.Filters.Add(identity));
            }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", baseFactory.Token());

        Assert.False(operations.Entry.IsRead);
        Assert.Null(operations.Entry.ReadAtUtc);
        var path = $"/api/v1/notifications/{module}/{NotificationId}";
        if (method == "PATCH")
            path += "/read";

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, identity.Calls);
        Assert.Equal(0, accounts.Calls);
        Assert.Equal(0, operations.AccessCalls);
        Assert.Equal(0, operations.RepositoryCalls);
        Assert.False(operations.Entry.IsRead);
        Assert.Null(operations.Entry.ReadAtUtc);
    }

    // Observe the real request without replacing authentication or identity.
    private sealed class NotificationIdentityProbe(bool expectConfirmed = false) : IActionFilter
    {
        public int Calls { get; private set; }

        public void OnActionExecuting(ActionExecutingContext context)
        {
            Assert.IsType<NotificationsController>(context.Controller);
            Assert.True(context.HttpContext.User.Identity?.IsAuthenticated);
            Assert.Equal(AuthenticationFactory.Subject.ToString(),
                Assert.Single(context.HttpContext.User.FindAll("sub")).Value);
            var identity = context.HttpContext.RequestServices
                .GetRequiredService<IOnboardingIdentity>();
            Assert.IsType<OnboardingIdentity>(identity);
            Assert.Equal(expectConfirmed, identity.IsConfirmedFor(AuthenticationFactory.Subject));
            if (expectConfirmed)
            {
                Assert.Contains(context.HttpContext.Features,
                    feature => feature.Key.FullName ==
                        "Andril.API.Authentication.ConfirmedIdentityFeature");
            }
            else
            {
                Assert.DoesNotContain(context.HttpContext.Features,
                    feature => feature.Key.FullName ==
                        "Andril.API.Authentication.ConfirmedIdentityFeature");
            }
            Calls++;
        }

        public void OnActionExecuted(ActionExecutedContext context) { }
    }

    // Test-only sentinels: access must never reach the application-service
    // dependency or repository. The PATCH sentinel would mutate the entry.
    private sealed class NotificationOperationProbe :
        INotificationRecipientAccessReader, INotificationRepository
    {
        private int _accessCalls;
        private int _repositoryCalls;
        public int AccessCalls => Volatile.Read(ref _accessCalls);
        public int RepositoryCalls => Volatile.Read(ref _repositoryCalls);
        public NotificationEntry Entry { get; }

        public NotificationOperationProbe(string module)
        {
            Entry = new NotificationEntry(
                Guid.Parse(NotificationId),
                new NotificationModuleScope(
                    Enum.Parse<NotificationModule>(module, ignoreCase: true),
                    Guid.Parse("22222222-2222-2222-2222-222222222222")),
                "test", "Synthetic notification", null,
                new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        }

        public Task<NotificationModuleScope?> ResolveOwnedActiveScopeAsync(
            Guid authenticatedAccountId, NotificationModule module,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _accessCalls);
            throw new InvalidOperationException("Denied request reached notification access.");
        }

        private void RejectRepositoryCall()
        {
            Interlocked.Increment(ref _repositoryCalls);
            throw new InvalidOperationException("Denied request reached notification persistence.");
        }

        public Task AddAsync(NotificationEntry notification,
            CancellationToken cancellationToken = default)
        {
            RejectRepositoryCall();
            return Task.CompletedTask;
        }

        public Task<NotificationEntry?> FindAsync(NotificationModuleScope recipientScope,
            Guid notificationId, CancellationToken cancellationToken = default)
        {
            RejectRepositoryCall();
            return Task.FromResult<NotificationEntry?>(null);
        }

        public Task<System.Collections.Generic.IReadOnlyList<NotificationEntry>> ListLatestAsync(
            NotificationModuleScope recipientScope, int maxItems,
            CancellationToken cancellationToken = default)
        {
            RejectRepositoryCall();
            return Task.FromResult<System.Collections.Generic.IReadOnlyList<NotificationEntry>>(
                Array.Empty<NotificationEntry>());
        }

        public Task<bool> TryMarkReadAsync(NotificationModuleScope recipientScope,
            Guid notificationId, DateTimeOffset readAtUtc,
            CancellationToken cancellationToken = default)
        {
            Entry.MarkAsRead(readAtUtc);
            RejectRepositoryCall();
            return Task.FromResult(false);
        }
    }

    // SECTION C:
    // Test-only account dependency.
    // No real PostgreSQL connection.

    private sealed class FakeAccountService : IAccountService
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<AccountDto?> GetMeAsync(
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            return Task.FromResult<AccountDto?>(null);
        }

        public Task<AccountDto> InitializeAsync(
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException(
                "Account initialization is not allowed in this test.");
        }
    }

    private sealed class UnconfirmedUserHandler : HttpMessageHandler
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

    private sealed class AdvancingClockVerifier : ISupabaseUserVerifier
    {
        public MutableTimeProvider? Clock { get; set; }
        public TimeSpan AdvanceBy { get; set; }

        public Task<SupabaseUserVerification> VerifyAsync(Guid subject, string accessToken, CancellationToken cancellationToken)
        {
            if (Clock is not null && AdvanceBy > TimeSpan.Zero)
                Clock.Advance(AdvanceBy);

            return Task.FromResult(subject == AuthenticationFactory.Subject
                ? SupabaseUserVerification.Confirmed
                : SupabaseUserVerification.Unauthorized);
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class ConfigurableSessionReader : IProviderCurrentSessionReader
    {
        public ProviderCurrentSession Next { get; set; } = new(Guid.Empty, Guid.Empty, false, null, "unset");
        public bool ThrowContractError { get; set; }

        public Task<ProviderCurrentSession> ReadAsync(Guid subject, Guid session, CancellationToken token)
        {
            if (ThrowContractError)
                throw new FinancialContractException("provider_session_contract");

            return Task.FromResult(Next);
        }
    }

    private sealed class ConfigurableOwnedSessionStatusReader : IOwnedSessionStatusReader
    {
        public bool? Active { get; set; }
        public bool ThrowUnavailable { get; set; }

        public Task<bool?> ReadActiveAsync(Guid subject, Guid session, CancellationToken ct)
        {
            if (ThrowUnavailable)
                throw new InvalidOperationException("owned_session_unavailable");

            return Task.FromResult(Active);
        }
    }
}
