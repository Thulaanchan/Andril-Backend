using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using Andril.API.Communication;
using Andril.API.Authentication;
using Andril.API.Integrations.RTC;
using Andril.API.Integrations.Storage;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Communication.Chat;
using Andril.Communication.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Communication;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Andril.API.Extensions;

/// <summary>
/// Opt-in persistent Chat, fail-closed MoodTone enforcement, SignalR realtime hub,
/// and LiveKit calling runtime (<c>B03-T26</c>, <c>B03-T27</c>, <c>B05-T11</c>, <c>B05-T12</c>, <c>B05-T14</c>).
/// Gated strictly behind <c>Communication:Chat:Enabled = true</c>,
/// <c>Communication:Chat:RealtimeEnabled = true</c>, and <c>Communication:Calling:Enabled = true</c> (<c>false</c> by default).
/// Keeps <c>ChatDbContext</c> untouched and Calling/LiveKit fail-closed when unconfigured.
/// </summary>
public static class CommunicationChatRuntimeExtensions
{
    public static IServiceCollection AddVerifiedCommunicationChatRuntime(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var chatEnabled = configuration.GetValue<bool>("Communication:Chat:Enabled");
        var callingEnabled = configuration.GetValue<bool>("Communication:Calling:Enabled");
        var streamingEnabled = configuration.GetValue<bool>("Communication:LiveStreaming:Enabled");
        var attachmentCleanupEnabled = configuration.GetValue<bool>("Communication:Chat:Attachments:CleanupWorker:Enabled");
        if (!chatEnabled && !callingEnabled && !streamingEnabled && !attachmentCleanupEnabled)
            return services;

        var connectionString = configuration.GetConnectionString("AndrilAccounts");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Persistent Chat runtime requires ConnectionStrings:AndrilAccounts.");

        var messagingConnection = configuration.GetConnectionString("AndrilMessagingRuntime");
        var issuerConnection = configuration.GetConnectionString("AndrilMessagingGrantIssuer");
        if (!ValidMessagingConnections(connectionString, messagingConnection, issuerConnection))
            throw new InvalidOperationException("Persistent Chat requires separate restricted Messaging runtime and grant issuer connections.");

        var realtimeEnabled = chatEnabled && configuration.GetValue<bool>("Communication:Chat:RealtimeEnabled");

        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpContextAccessor();
        services.TryAddScoped<Andril.Shared.Authentication.ICurrentUser, Andril.API.Authentication.HttpCurrentUser>();
        services.TryAddScoped<Andril.Common.Accounts.Onboarding.IOnboardingIdentity, Andril.API.Authentication.OnboardingIdentity>();
        services.AddDbContext<MessagingStoreDbContext>(options =>
            options.UseNpgsql(messagingConnection, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Messaging", "andril_chat")));
        services.TryAddScoped<VerifiedChatWebhookEvidence>();
        services.TryAddScoped<IChatOperationGrantIssuer, PostgresChatOperationGrantIssuer>();
        services.TryAddScoped<PostgresMessagingStore>();
        services.AddDataProtection();
        services.TryAddSingleton<IncomingCallCursorCodec>();
        services.AddCommunicationAuthorizationAdapter();

        if (realtimeEnabled)
        {
            services.AddSignalR(options => options.EnableDetailedErrors = false);
        }

        if (callingEnabled || streamingEnabled)
        {
            LiveKitCallingClient.AddHttpClient(services, configuration);
            services.TryAddScoped<LiveKitCallingClient>();
            services.TryAddScoped<LiveKitStreamingTokenIssuer>();
        }

        if (streamingEnabled && configuration.GetValue<bool>("Communication:LiveStreaming:CleanupWorker:Enabled"))
            services.AddHostedService<LiveStreamCleanupHostedService>();

        var attachmentsEnabled = chatEnabled &&
            configuration.GetValue<bool>("Communication:Chat:Attachments:Enabled");
        if (attachmentsEnabled || attachmentCleanupEnabled)
        {
            var storageSection = configuration.GetSection("Communication:Chat:Attachments:Storage");
            var storageOptions = new SupabaseBucketStorageOptions();
            storageSection.Bind(storageOptions);
            if (storageOptions.TryResolveTrustedOrigin(SupabaseChatAttachmentStorage.Bucket, out _))
            {
                services.Configure<SupabaseBucketStorageOptions>(
                    SupabaseChatAttachmentStorage.OptionsName, storageSection);
                services.AddHttpClient<ISupabasePrivateStorageClient, SupabasePrivateStorageClient>()
                    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                    {
                        AllowAutoRedirect = false,
                        UseCookies = false,
                        ConnectTimeout = TimeSpan.FromSeconds(5),
                        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
                    })
                    .RedactLoggedHeaders(_ => true)
                    .RemoveAllLoggers();
                services.TryAddScoped<IPrivateChatAttachmentStorage, SupabaseChatAttachmentStorage>();
            }

            if (attachmentCleanupEnabled &&
                services.Any(descriptor => descriptor.ServiceType == typeof(IPrivateChatAttachmentStorage)))
                services.AddHostedService<ChatAttachmentCleanupHostedService>();
        }

        services.AddSingleton(new ChatRuntimeOptions(chatEnabled, realtimeEnabled, callingEnabled,
            streamingEnabled, attachmentsEnabled));
        return services;
    }

    private static bool ValidMessagingConnections(string accounts, string? runtime, string? issuer)
    {
        if (string.IsNullOrWhiteSpace(runtime) || string.IsNullOrWhiteSpace(issuer)) return false;
        try
        {
            var a = new NpgsqlConnectionStringBuilder(accounts);
            var r = new NpgsqlConnectionStringBuilder(runtime);
            var i = new NpgsqlConnectionStringBuilder(issuer);
            static string Role(string? user) => user?.Split('.', 2)[0] ?? "";
            static string Suffix(string? user)
            {
                var index = user?.IndexOf('.') ?? -1;
                return index < 0 ? "" : user![index..];
            }
            static bool Secure(NpgsqlConnectionStringBuilder x) =>
                !string.IsNullOrWhiteSpace(x.Host) && !string.IsNullOrWhiteSpace(x.Database)
                && (!string.IsNullOrWhiteSpace(x.Password) || !string.IsNullOrWhiteSpace(x.Passfile))
                && (x.Host is "127.0.0.1" or "localhost" or "::1"
                    || (x.SslMode == SslMode.VerifyFull && !string.IsNullOrWhiteSpace(x.RootCertificate)));
            return Secure(a) && Secure(r) && Secure(i)
                && Role(r.Username) == "andril_chat_runtime"
                && Role(i.Username) == "andril_chat_grant_issuer"
                && Suffix(a.Username) == Suffix(r.Username)
                && Suffix(a.Username) == Suffix(i.Username)
                && a.Username != r.Username && a.Username != i.Username
                && string.Equals(r.Host, a.Host, StringComparison.OrdinalIgnoreCase)
                && string.Equals(i.Host, a.Host, StringComparison.OrdinalIgnoreCase)
                && r.Port == a.Port && i.Port == a.Port
                && r.Database == a.Database && i.Database == a.Database
                && (a.Host is "127.0.0.1" or "localhost" or "::1"
                    || (string.Equals(a.RootCertificate, r.RootCertificate, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(a.RootCertificate, i.RootCertificate, StringComparison.OrdinalIgnoreCase)));
        }
        catch (ArgumentException) { return false; }
    }

    public static WebApplication MapVerifiedCommunicationChatRuntime(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var options = app.Services.GetService<ChatRuntimeOptions>();
        if (options is null)
            return app;

        if (options.ChatEnabled)
        {
            MapChatEndpoints(app);
            if (options.ChatAttachmentsEnabled)
                MapChatAttachmentEndpoints(app);
            if (options.RealtimeEnabled)
            {
                app.MapHub<VerifiedChatHub>("/hubs/chat")
                    .RequireAuthorization()
                    .WithMetadata(new ConfirmedIdentityRequired());
            }
        }

        if (options.CallingEnabled)
        {
            MapCallingEndpoints(app);
        }
        if (options.LiveStreamingEnabled)
            MapLiveStreamingEndpoints(app);

        return app;
    }

    private static void MapChatEndpoints(WebApplication app)
    {
        var group = app.MapGroup("/api/v1/communication/chat")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired());

        group.MapGet("/conversations", async (
            string module,
            int? limit,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
                return Results.Unauthorized();

            if (!TryParseChatModule(module, out var parsedModule))
                return Results.BadRequest(new { error = "invalid_chat_query" });

            var actor = await authorizer.AuthorizeModuleAsync(parsedModule, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            var boundedLimit = Math.Clamp(limit ?? 50, 1, 100);
            var items = await store.ListConversationsAsync(
                subject,
                parsedModule,
                actor.ModuleProfileId,
                boundedLimit,
                cancellationToken);

            return Results.Ok(items.Select(x => new
            {
                conversationId = x.ConversationId,
                kind = x.Kind,
                groupId = x.GroupId,
                lastMessageAtUtc = x.LastMessageAtUtc,
                unreadCount = x.UnreadCount
            }));
        });

        group.MapPost("/conversations", async (
            CreateConversationHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
                return Results.Unauthorized();

            if (request is null ||
                request.ConversationId == Guid.Empty ||
                request.PeerProfileId == Guid.Empty ||
                !TryParseChatModule(request.Module, out var module))
            {
                return Results.BadRequest(new { error = "invalid_chat_conversation_request" });
            }

            var actor = await authorizer.AuthorizeConversationAsync(module, request.ConversationId, cancellationToken);
            if (actor is null || module is not (ChatModule.Social or ChatModule.Hobbies) ||
                actor.DirectPeerProfileId != request.PeerProfileId)
                return Results.Forbid();

            var created = await store.CreateOrGetConversationAsync(
                subject,
                module,
                request.ConversationId,
                actor.ModuleProfileId,
                request.PeerProfileId,
                cancellationToken);

            return created
                ? Results.Ok(new { conversationId = request.ConversationId, module = request.Module })
                : Results.Forbid();
        });

        group.MapPost("/conversations/group", async (
            CreateOrSyncGroupConversationHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
                return Results.Unauthorized();

            if (request is null ||
                request.ConversationId == Guid.Empty ||
                request.GroupId == Guid.Empty ||
                !TryParseChatModule(request.Module, out var module))
            {
                return Results.BadRequest(new { error = "invalid_group_conversation_request" });
            }

            var actor = await authorizer.AuthorizeConversationAsync(module, request.GroupId, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            var resolved = await store.CreateOrSyncGroupConversationAsync(
                subject,
                module,
                request.ConversationId,
                request.GroupId,
                actor.ModuleProfileId,
                cancellationToken);

            return resolved is { } convId
                ? Results.Ok(new { conversationId = convId, groupId = request.GroupId, module = request.Module })
                : Results.Forbid();
        });

        group.MapPost("/conversations/{conversationId:guid}/messages", async (
            Guid conversationId,
            AppendChatMessageHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            IConfiguration configuration,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
                return Results.Unauthorized();

            if (request is null ||
                conversationId == Guid.Empty ||
                !TryParseChatModule(request.Module, out var module))
            {
                return Results.BadRequest(new { error = "invalid_chat_message_request" });
            }

            var actor = await authorizer.AuthorizeConversationAsync(module, conversationId, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            try
            {
                var saved = await store.AppendMessageAsync(
                    subject,
                    module,
                    conversationId,
                    actor.ModuleProfileId,
                    request.MessageId == Guid.Empty ? Guid.NewGuid() : request.MessageId,
                    request.Text,
                    request.MoodTone,
                    cancellationToken,
                    SocialMoodToneVocabularyConfiguration.Read(configuration));

                if (saved is null) return Results.Forbid();
                var hub = services.GetService<IHubContext<VerifiedChatHub>>();
                await VerifiedChatHub.NotifyPersistedMessageAsync(
                    hub?.Clients.Group(VerifiedChatHub.GroupKey(saved.Module, saved.ConversationId)),
                    saved, services.GetRequiredService<ILogger<VerifiedChatHub>>(), cancellationToken);
                return Results.Created($"/api/v1/communication/chat/conversations/{conversationId:D}/messages", new
                    {
                        messageId = saved.MessageId,
                        conversationId = saved.ConversationId,
                        module = request.Module,
                        text = saved.Text,
                        moodTone = saved.MoodTone,
                        createdAtUtc = saved.CreatedAtUtc
                    });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = "chat_message_rejected", detail = ex.Message });
            }
        });

        group.MapGet("/conversations/{conversationId:guid}/messages", async (
            Guid conversationId,
            string module,
            DateTimeOffset? beforeUtc,
            int? limit,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
                return Results.Unauthorized();

            if (conversationId == Guid.Empty || !TryParseChatModule(module, out var parsedModule))
                return Results.BadRequest(new { error = "invalid_chat_query" });

            var actor = await authorizer.AuthorizeConversationAsync(parsedModule, conversationId, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            var boundedLimit = Math.Clamp(limit ?? 50, 1, 100);
            var items = await store.ReadMessagesBeforeAsync(
                subject,
                parsedModule,
                conversationId,
                actor.ModuleProfileId,
                beforeUtc,
                boundedLimit,
                cancellationToken);

            return Results.Ok(items.Select(x => new
            {
                messageId = x.MessageId,
                conversationId = x.ConversationId,
                senderProfileId = x.SenderProfileId,
                text = x.Text,
                moodTone = x.MoodTone,
                createdAtUtc = x.CreatedAtUtc
            }));
        });

        group.MapPost("/conversations/{conversationId:guid}/messages/{messageId:guid}/receipts", async (
            Guid conversationId,
            Guid messageId,
            ChatMessageReceiptHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
                return Results.Unauthorized();

            if (request is null ||
                conversationId == Guid.Empty ||
                messageId == Guid.Empty ||
                !TryParseChatModule(request.Module, out var parsedModule))
            {
                return Results.BadRequest(new { error = "invalid_chat_receipt_request" });
            }

            var actor = await authorizer.AuthorizeConversationAsync(parsedModule, conversationId, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            var kind = request.Read ? "read" : "delivered";
            var recorded = await store.RecordMessageReceiptAsync(
                subject,
                parsedModule,
                conversationId,
                actor.ModuleProfileId,
                messageId,
                kind,
                cancellationToken);

            return recorded ? Results.NoContent() : Results.Forbid();
        });

        group.MapGet("/conversations/{conversationId:guid}/messages/{messageId:guid}/receipts", async (
            Guid conversationId,
            Guid messageId,
            string module,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
                return Results.Unauthorized();

            if (conversationId == Guid.Empty || messageId == Guid.Empty || !TryParseChatModule(module, out var parsedModule))
                return Results.BadRequest(new { error = "invalid_chat_receipt_query" });

            var actor = await authorizer.AuthorizeConversationAsync(parsedModule, conversationId, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            var receipts = await store.ReadMessageReceiptsAsync(
                subject,
                parsedModule,
                conversationId,
                actor.ModuleProfileId,
                messageId,
                cancellationToken);

            return Results.Ok(receipts.Select(r => new
            {
                recipientProfileId = r.ReaderProfileId,
                deliveredAtUtc = r.DeliveredAtUtc,
                readAtUtc = r.ReadAtUtc
            }));
        });
    }

    private static void MapCallingEndpoints(WebApplication app)
    {
        var calls = app.MapGroup("/api/v1/communication/calls")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired())
            .WithTags("Communication Calling");

        calls.MapGet("/incoming", async (
            string module, string? cursor, int? limit,
            HttpContext httpContext, ICurrentUser currentUser, IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer, PostgresMessagingStore store,
            IncomingCallCursorCodec cursors, CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "private, no-store";
            if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
                return Results.Unauthorized();
            if (!TryParseChatModule(module, out var parsedModule) || limit is < 1 or > 100)
                return Results.BadRequest(new { error = "invalid_incoming_call_query" });
            var actor = await authorizer.AuthorizeModuleAsync(parsedModule, cancellationToken);
            if (actor is null || actor.VerifiedSubjectId != subject || actor.Module != parsedModule)
                return Results.Forbid();
            if (!cursors.TryDecode(cursor, subject, parsedModule, actor.ModuleProfileId, out var after))
                return Results.BadRequest(new { error = "invalid_incoming_call_query" });
            var page = await store.DiscoverIncomingCallsAsync(subject, parsedModule,
                actor.ModuleProfileId, after, limit ?? 25, cancellationToken);
            return Results.Ok(new IncomingCallsHttpResponse(page.Items, page.NextPosition is { } next
                ? cursors.Encode(subject, parsedModule, actor.ModuleProfileId, next) : null));
        });

        calls.MapPost("/", async (
            InitiateCallHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            LiveKitCallingClient liveKit,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
                return Results.Unauthorized();

            if (request is null ||
                request.ConversationId == Guid.Empty ||
                request.CallId == Guid.Empty ||
                request.CalleeProfileId == Guid.Empty ||
                !TryParseChatModule(request.Module, out var module) ||
                request.CallType?.Trim().ToLowerInvariant() is not ("audio" or "video"))
            {
                return Results.BadRequest(new { error = "invalid_call_request" });
            }

            if (!liveKit.IsConfigured)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            var actor = await authorizer.AuthorizeConversationAsync(module, request.ConversationId, cancellationToken);
            if (actor is null || actor.ModuleProfileId == request.CalleeProfileId)
                return Results.Forbid();

            var roomName = $"andril-{module.ToString().ToLowerInvariant()}-{request.CallId:N}";
            var createdSession = await store.CreateCallSessionAsync(
                request.CallId,
                module,
                request.ConversationId,
                request.CallType.Trim().ToLowerInvariant(),
                roomName,
                subject,
                actor.ModuleProfileId,
                request.CalleeProfileId,
                cancellationToken);
            if (!createdSession)
                return Results.Forbid();

            var roomCreated = await liveKit.CreateOrGetRoomAsync(roomName, cancellationToken);
            if (!roomCreated)
            {
                await store.TransitionCallSessionAuthorizedAsync(subject, module,
                    request.ConversationId, actor.ModuleProfileId,
                    request.CallId, 1, "failed", cancellationToken);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            await store.TransitionCallSessionAuthorizedAsync(subject, module,
                request.ConversationId, actor.ModuleProfileId,
                request.CallId, 1, "ringing", cancellationToken);
            return Results.Created($"/api/v1/communication/calls/{request.CallId:D}", new
            {
                callId = request.CallId,
                conversationId = request.ConversationId,
                module = request.Module,
                status = "ringing",
                version = 2L
            });
        });

        calls.MapGet("/{callId:guid}", async (
            Guid callId,
            string module,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
                return Results.Unauthorized();

            if (callId == Guid.Empty || !TryParseChatModule(module, out var parsedModule))
                return Results.BadRequest(new { error = "invalid_call_query" });

            var actor = await authorizer.AuthorizeModuleAsync(parsedModule, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            var session = await store.ReadCallSessionAsync(subject, parsedModule, callId, actor.ModuleProfileId, cancellationToken);
            if (session is null)
                return Results.NotFound();

            return Results.Ok(new
            {
                callId = session.CallId,
                conversationId = session.ConversationId,
                callType = session.CallType,
                status = session.Status,
                version = session.Version,
                updatedAtUtc = session.UpdatedAtUtc
            });
        });

        calls.MapPost("/{callId:guid}/accept", (
            Guid callId,
            CallTransitionHttpRequest request,
            HttpContext ctx,
            ICurrentUser cu,
            IOnboardingIdentity id,
            IChatAccessAuthorizer auth,
            PostgresMessagingStore store,
            LiveKitCallingClient lk,
            CancellationToken ct) =>
            HandleCallParticipantTransitionAsync(callId, request, "accepted", false, true, false, ctx, cu, id, auth, store, lk, ct));

        calls.MapPost("/{callId:guid}/reject", (
            Guid callId,
            CallTransitionHttpRequest request,
            HttpContext ctx,
            ICurrentUser cu,
            IOnboardingIdentity id,
            IChatAccessAuthorizer auth,
            PostgresMessagingStore store,
            LiveKitCallingClient lk,
            CancellationToken ct) =>
            HandleCallParticipantTransitionAsync(callId, request, "rejected", false, true, true, ctx, cu, id, auth, store, lk, ct));

        calls.MapPost("/{callId:guid}/cancel", (
            Guid callId,
            CallTransitionHttpRequest request,
            HttpContext ctx,
            ICurrentUser cu,
            IOnboardingIdentity id,
            IChatAccessAuthorizer auth,
            PostgresMessagingStore store,
            LiveKitCallingClient lk,
            CancellationToken ct) =>
            HandleCallParticipantTransitionAsync(callId, request, "cancelled", true, false, true, ctx, cu, id, auth, store, lk, ct));

        calls.MapPost("/{callId:guid}/end", (
            Guid callId,
            CallTransitionHttpRequest request,
            HttpContext ctx,
            ICurrentUser cu,
            IOnboardingIdentity id,
            IChatAccessAuthorizer auth,
            PostgresMessagingStore store,
            LiveKitCallingClient lk,
            CancellationToken ct) =>
            HandleCallParticipantTransitionAsync(callId, request, "ended", false, false, true, ctx, cu, id, auth, store, lk, ct));

        calls.MapPost("/{callId:guid}/token", async (
            Guid callId,
            string module,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            LiveKitCallingClient liveKit,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
                return Results.Unauthorized();

            if (callId == Guid.Empty || !TryParseChatModule(module, out var parsedModule))
                return Results.BadRequest(new { error = "invalid_call_token_request" });

            if (!liveKit.IsConfigured)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            var actor = await authorizer.AuthorizeModuleAsync(parsedModule, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            var session = await store.ReadCallSessionAsync(subject, parsedModule, callId, actor.ModuleProfileId, cancellationToken);
            if (session is null)
                return Results.Forbid();

            // Revalidate conversation authorization immediately before issuing RTC token (catches unmatch/block/suspension).
            var convActor = await authorizer.AuthorizeConversationAsync(parsedModule, session.ConversationId, cancellationToken);
            if (convActor is null || convActor.ModuleProfileId != actor.ModuleProfileId)
                return Results.Forbid();

            if (session.Status is not ("accepted" or "connecting" or "active"))
                return Results.Conflict(new { error = "call_not_joinable", status = session.Status });

            if (session.Status == "accepted")
                await store.TransitionCallSessionAuthorizedAsync(subject, parsedModule,
                    session.ConversationId, actor.ModuleProfileId,
                    session.CallId, session.Version, "connecting", cancellationToken);

            var credential = liveKit.IssueParticipantToken(session.RoomName, actor.ModuleProfileId.ToString("N"), session.CallType);
            return Results.Ok(new
            {
                endpoint = credential.RtcEndpoint.ToString(),
                room = credential.RoomName,
                identity = credential.Identity,
                token = credential.Token,
                expiresAtUtc = credential.ExpiresAtUtc
            });
        });

        app.MapPost("/api/v1/communication/calls/webhooks/livekit", async (
            HttpContext httpContext,
            LiveKitCallingClient liveKit,
            VerifiedChatWebhookEvidence webhookEvidence,
            PostgresMessagingStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (!liveKit.IsConfigured)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            using var ms = new MemoryStream();
            await httpContext.Request.Body.CopyToAsync(ms, cancellationToken);
            var rawBody = ms.ToArray();
            var authHeader = httpContext.Request.Headers.Authorization.ToString();

            var evt = liveKit.VerifyWebhook(rawBody, authHeader);
            if (evt is null)
                return Results.Unauthorized();

            webhookEvidence.Accept(evt);

            var recorded = await store.TryRecordCallWebhookEventAsync(
                evt.EventId,
                evt.RoomName,
                evt.EventKind,
                evt.Fingerprint,
                cancellationToken);

            return Results.Ok(new { accepted = true, deduplicated = !recorded });
        }).AllowAnonymous();
    }

    private static void MapLiveStreamingEndpoints(WebApplication app)
    {
        var streams = app.MapGroup("/api/v1/communication/streams")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired())
            .WithTags("Communication Live Streaming");

        streams.MapPost("/", async (
            CreateLiveStreamHttpRequest request, HttpContext ctx, ICurrentUser current,
            IOnboardingIdentity identity, IChatAccessAuthorizer auth, PostgresMessagingStore store,
            LiveKitCallingClient liveKit, IConfiguration config, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            if (!IsConfirmedCaller(ctx, current, identity, out var subject)) return Results.Unauthorized();
            if (request is null || request.ConversationId == Guid.Empty || request.IdempotencyKey == Guid.Empty ||
                !TryParseChatModule(request.Module, out var module))
                return Results.BadRequest(new { error = "invalid_stream_request" });
            var policy = LiveStreamingRuntimePolicy.Read(config);
            if (!policy.IsConfigured || !liveKit.IsConfigured)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var actor = await auth.AuthorizeConversationAsync(module, request.ConversationId, ct);
            if (actor is null || actor.VerifiedSubjectId != subject || actor.Module != module)
                return Results.Forbid();

            var streamId = Guid.NewGuid();
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{module}:{request.ConversationId:D}:{actor.ModuleProfileId:D}")));
            var roomName = $"andril-stream-{module.ToString().ToLowerInvariant()}-{streamId:N}";
            var now = DateTimeOffset.UtcNow;
            var expires = now.AddSeconds(policy.MaximumDurationSeconds);
            var createdId = await store.CreateLiveStreamAsync(subject, module, request.ConversationId,
                actor.ModuleProfileId, streamId, roomName, request.IdempotencyKey, fingerprint,
                policy.MaximumParticipants, expires, ct);
            if (createdId is null) return Results.Conflict(new { error = "stream_creation_denied" });
            var session = await store.ReadLiveStreamAsync(subject, module, request.ConversationId,
                actor.ModuleProfileId, createdId.Value, ct);
            if (session is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            return Results.Created($"/api/v1/communication/streams/{session.StreamId:D}", new
            {
                streamId = session.StreamId, module = request.Module, conversationId = session.ConversationId,
                status = session.State, expiresAtUtc = session.ExpiresAtUtc, version = session.Version
            });
        });

        streams.MapPost("/{streamId:guid}/start", async (
            Guid streamId, LiveStreamTransitionHttpRequest request, HttpContext ctx, ICurrentUser current,
            IOnboardingIdentity identity, IChatAccessAuthorizer auth, PostgresMessagingStore store,
            LiveKitCallingClient liveKit, IConfiguration config, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            if (!IsConfirmedCaller(ctx, current, identity, out var subject)) return Results.Unauthorized();
            if (request is null || streamId == Guid.Empty || request.ConversationId == Guid.Empty ||
                request.ExpectedVersion < 1 || !TryParseChatModule(request.Module, out var module))
                return Results.BadRequest(new { error = "invalid_stream_transition" });
            var policy = LiveStreamingRuntimePolicy.Read(config);
            if (!policy.IsConfigured || !liveKit.IsConfigured)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var actor = await auth.AuthorizeConversationAsync(module, request.ConversationId, ct);
            if (actor is null || actor.VerifiedSubjectId != subject) return Results.Forbid();
            var session = await store.ReadLiveStreamAsync(subject, module, request.ConversationId,
                actor.ModuleProfileId, streamId, ct);
            if (session is null || session.HostProfileId != actor.ModuleProfileId)
                return Results.NotFound();
            if (!await liveKit.CreateOrGetStreamingRoomAsync(session.RoomName, session.ParticipantLimit, ct))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var transitioned = await store.TransitionLiveStreamAsync(subject, module, request.ConversationId,
                actor.ModuleProfileId, streamId, request.ExpectedVersion, "live", ct);
            if (!transitioned)
            {
                var currentSession = await store.ReadLiveStreamAsync(subject, module, request.ConversationId,
                    actor.ModuleProfileId, streamId, ct);
                if (currentSession?.State != "live")
                    return Results.Conflict(new { error = "stream_transition_conflict" });
                return Results.Ok(new { streamId, status = "live", version = currentSession.Version });
            }
            return Results.Ok(new { streamId, status = "live", version = request.ExpectedVersion + 1 });
        });

        streams.MapGet("/{streamId:guid}", async (
            Guid streamId, string module, Guid conversationId, HttpContext ctx, ICurrentUser current,
            IOnboardingIdentity identity, IChatAccessAuthorizer auth, PostgresMessagingStore store,
            LiveKitCallingClient liveKit,
            CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            if (!IsConfirmedCaller(ctx, current, identity, out var subject)) return Results.Unauthorized();
            if (streamId == Guid.Empty || conversationId == Guid.Empty || !TryParseChatModule(module, out var parsed))
                return Results.BadRequest(new { error = "invalid_stream_query" });
            var actor = await auth.AuthorizeConversationAsync(parsed, conversationId, ct);
            if (actor is null || actor.VerifiedSubjectId != subject) return Results.Forbid();
            var session = await store.ReadLiveStreamAsync(subject, parsed, conversationId, actor.ModuleProfileId, streamId, ct);
            if (session is { State: "pending" or "live" } && session.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            {
                if (!liveKit.IsConfigured) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                if (!await store.TransitionLiveStreamAsync(subject, parsed, conversationId, actor.ModuleProfileId,
                    streamId, session.Version, "expired", ct))
                {
                    session = await store.ReadLiveStreamAsync(subject, parsed, conversationId,
                        actor.ModuleProfileId, streamId, ct);
                    if (session is { State: "pending" or "live" })
                        return Results.Conflict(new { error = "stream_expiry_conflict" });
                }
                if (session is not null && !await liveKit.CloseRoomAsync(session.RoomName, ct))
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                session = await store.ReadLiveStreamAsync(subject, parsed, conversationId, actor.ModuleProfileId, streamId, ct);
            }
            if (session?.State == "expired")
            {
                if (!liveKit.IsConfigured || !await liveKit.CloseRoomAsync(session.RoomName, ct))
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            return session is null ? Results.NotFound() : Results.Ok(new
            {
                streamId = session.StreamId, module, conversationId, hostProfileId = session.HostProfileId,
                status = session.State, expiresAtUtc = session.ExpiresAtUtc, version = session.Version
            });
        });

        streams.MapPost("/{streamId:guid}/join", async (
            Guid streamId, LiveStreamTargetHttpRequest request, HttpContext ctx, ICurrentUser current,
            IOnboardingIdentity identity, IChatAccessAuthorizer auth, PostgresMessagingStore store,
            LiveKitStreamingTokenIssuer tokens, IConfiguration config, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            if (!IsConfirmedCaller(ctx, current, identity, out var subject)) return Results.Unauthorized();
            if (request is null || streamId == Guid.Empty || request.ConversationId == Guid.Empty ||
                !TryParseChatModule(request.Module, out var module))
                return Results.BadRequest(new { error = "invalid_stream_join" });
            var policy = LiveStreamingRuntimePolicy.Read(config);
            if (!policy.IsConfigured) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var actor = await auth.AuthorizeConversationAsync(module, request.ConversationId, ct);
            if (actor is null || actor.VerifiedSubjectId != subject) return Results.Forbid();
            var session = await store.ReadLiveStreamAsync(subject, module, request.ConversationId, actor.ModuleProfileId, streamId, ct);
            if (session is null) return Results.NotFound();
            var role = await store.JoinLiveStreamAsync(subject, module, request.ConversationId, actor.ModuleProfileId, streamId, ct);
            if (role is not ("host" or "viewer")) return Results.Conflict(new { error = "stream_not_joinable" });
            try
            {
                var credential = role == "host"
                    ? tokens.IssueHostToken(session.RoomName, actor.ModuleProfileId)
                    : tokens.IssueViewerToken(session.RoomName, actor.ModuleProfileId);
                return Results.Ok(new { credential.RtcEndpoint, credential.RoomName, credential.Identity,
                    credential.Token, credential.ExpiresAtUtc, role });
            }
            catch (InvalidOperationException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        });

        streams.MapPost("/{streamId:guid}/leave", async (
            Guid streamId, LiveStreamTargetHttpRequest request, HttpContext ctx, ICurrentUser current,
            IOnboardingIdentity identity, IChatAccessAuthorizer auth, PostgresMessagingStore store,
            LiveKitCallingClient liveKit, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            if (!IsConfirmedCaller(ctx, current, identity, out var subject)) return Results.Unauthorized();
            if (request is null || streamId == Guid.Empty || request.ConversationId == Guid.Empty ||
                !TryParseChatModule(request.Module, out var module))
                return Results.BadRequest(new { error = "invalid_stream_leave" });
            var actor = await auth.AuthorizeConversationAsync(module, request.ConversationId, ct);
            if (actor is null || actor.VerifiedSubjectId != subject) return Results.Forbid();
            var session = await store.ReadLiveStreamAsync(subject, module, request.ConversationId, actor.ModuleProfileId, streamId, ct);
            if (session is null) return Results.NotFound();
            if (!await liveKit.RemoveStreamingParticipantAsync(session.RoomName, actor.ModuleProfileId.ToString("N"), ct))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (!await store.LeaveLiveStreamAsync(subject, module, request.ConversationId, actor.ModuleProfileId, streamId, ct))
                return Results.Conflict(new { error = "stream_leave_denied" });
            return Results.NoContent();
        });

        streams.MapPost("/{streamId:guid}/end", async (
            Guid streamId, LiveStreamTransitionHttpRequest request, HttpContext ctx, ICurrentUser current,
            IOnboardingIdentity identity, IChatAccessAuthorizer auth, PostgresMessagingStore store,
            LiveKitCallingClient liveKit, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            if (!IsConfirmedCaller(ctx, current, identity, out var subject)) return Results.Unauthorized();
            if (request is null || streamId == Guid.Empty || request.ConversationId == Guid.Empty ||
                request.ExpectedVersion < 1 || !TryParseChatModule(request.Module, out var module))
                return Results.BadRequest(new { error = "invalid_stream_transition" });
            var actor = await auth.AuthorizeConversationAsync(module, request.ConversationId, ct);
            if (actor is null || actor.VerifiedSubjectId != subject) return Results.Forbid();
            var session = await store.ReadLiveStreamAsync(subject, module, request.ConversationId, actor.ModuleProfileId, streamId, ct);
            if (session is null || session.HostProfileId != actor.ModuleProfileId) return Results.NotFound();
            var finalVersion = session.Version;
            var finalStatus = session.State;
            if (session.State is not ("ended" or "revoked" or "expired" or "failed"))
            {
                if (!await store.TransitionLiveStreamAsync(subject, module, request.ConversationId,
                    actor.ModuleProfileId, streamId, request.ExpectedVersion, "ended", ct))
                {
                    var currentSession = await store.ReadLiveStreamAsync(subject, module, request.ConversationId,
                        actor.ModuleProfileId, streamId, ct);
                    if (currentSession is null || currentSession.State is not ("ended" or "revoked" or "expired" or "failed"))
                        return Results.Conflict(new { error = "stream_transition_conflict" });
                    finalVersion = currentSession.Version;
                    finalStatus = currentSession.State;
                }
                else
                {
                    finalVersion = request.ExpectedVersion + 1;
                    finalStatus = "ended";
                }
            }
            if (!await liveKit.CloseRoomAsync(session.RoomName, ct))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            return Results.Ok(new { streamId, status = finalStatus, version = finalVersion });
        });

        app.MapPost("/api/v1/communication/streams/webhooks/livekit", async (
            HttpContext ctx, LiveKitCallingClient liveKit, VerifiedChatWebhookEvidence evidence,
            PostgresMessagingStore store, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!liveKit.IsConfigured)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            const int maximumWebhookBytes = 1_048_576;
            var rawBody = await ReadAttachmentBodyAsync(ctx.Request.Body, maximumWebhookBytes, ct);
            if (rawBody is null)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            if (rawBody.Length == 0)
                return Results.BadRequest(new { error = "invalid_stream_webhook" });

            var evt = liveKit.VerifyWebhook(rawBody, ctx.Request.Headers.Authorization.ToString());
            if (evt is null)
                return Results.Unauthorized();
            if (!evt.RoomName.StartsWith("andril-stream-", StringComparison.Ordinal))
                return Results.NotFound();

            evidence.Accept(evt);
            var recorded = await store.TryRecordLiveStreamWebhookEventAsync(
                evt.EventId, evt.RoomName, evt.EventKind, evt.ParticipantIdentity, evt.Fingerprint, ct);
            return Results.Ok(new { accepted = true, deduplicated = !recorded });
        })
            .AllowAnonymous()
            .WithName("ReceiveLiveStreamLiveKitWebhookV1")
            .Produces(200)
            .Produces(400)
            .Produces(401)
            .Produces(404)
            .Produces(413)
            .Produces(503);
    }

    private static async Task<IResult> HandleCallParticipantTransitionAsync(
        Guid callId,
        CallTransitionHttpRequest request,
        string nextStatus,
        bool requireCaller,
        bool requireCallee,
        bool closeRoom,
        HttpContext httpContext,
        ICurrentUser currentUser,
        IOnboardingIdentity onboardingIdentity,
        IChatAccessAuthorizer authorizer,
        PostgresMessagingStore store,
        LiveKitCallingClient liveKit,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        if (!IsConfirmedCaller(httpContext, currentUser, onboardingIdentity, out var subject))
            return Results.Unauthorized();

        if (callId == Guid.Empty || request is null || request.ExpectedVersion < 1 || !TryParseChatModule(request.Module, out var parsedModule))
            return Results.BadRequest(new { error = "invalid_call_transition_request" });

        var actor = await authorizer.AuthorizeModuleAsync(parsedModule, cancellationToken);
        if (actor is null)
            return Results.Forbid();

        var session = await store.ReadCallSessionAsync(subject, parsedModule, callId, actor.ModuleProfileId, cancellationToken);
        if (session is null)
            return Results.Forbid();

        if (requireCaller && session.CallerProfileId != actor.ModuleProfileId)
            return Results.Forbid();
        if (requireCallee && session.CalleeProfileId != actor.ModuleProfileId)
            return Results.Forbid();

        var transitioned = await store.TransitionCallSessionAuthorizedAsync(subject, parsedModule,
            session.ConversationId, actor.ModuleProfileId,
            callId, request.ExpectedVersion, nextStatus, cancellationToken);
        var finalVersion = request.ExpectedVersion + 1;
        if (!transitioned)
        {
            // A caller may retry after the terminal database transition committed but provider cleanup failed
            // or its acknowledgement was lost. Reconcile that exact terminal state and retry room deletion.
            var current = await store.ReadCallSessionAsync(subject, parsedModule, callId,
                actor.ModuleProfileId, cancellationToken);
            if (current is null || !string.Equals(current.Status, nextStatus, StringComparison.Ordinal))
                return Results.Conflict(new { error = "call_transition_conflict" });
            session = current;
            finalVersion = current.Version;
        }

        if (closeRoom && !await TryCloseCallRoomAsync(liveKit, session.RoomName, cancellationToken))
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

        return Results.Ok(new { callId, status = nextStatus, version = finalVersion });
    }

    internal static async Task<bool> TryCloseCallRoomAsync(
        LiveKitCallingClient liveKit,
        string roomName,
        CancellationToken cancellationToken)
    {
        return liveKit.IsConfigured && await liveKit.CloseRoomAsync(roomName, cancellationToken);
    }

    private static void MapChatAttachmentEndpoints(WebApplication app)
    {
        var attachments = app.MapGroup("/api/v1/communication/chat")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired())
            .WithTags("Communication Chat Attachments");

        attachments.MapPost("/conversations/{conversationId:guid}/attachments", async (
            Guid conversationId, string module, HttpContext ctx, ICurrentUser current,
            IOnboardingIdentity identity, IChatAccessAuthorizer auth, PostgresMessagingStore store,
            IConfiguration config, IServiceProvider services, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            if (!IsConfirmedCaller(ctx, current, identity, out var subject)) return Results.Unauthorized();
            if (conversationId == Guid.Empty || !TryParseChatModule(module, out var parsed))
                return Results.BadRequest(new { error = "invalid_attachment_target" });
            var actor = await auth.AuthorizeConversationAsync(parsed, conversationId, ct);
            if (actor is null || actor.VerifiedSubjectId != subject) return Results.Forbid();

            var policy = ChatAttachmentPolicyConfiguration.Read(config);
            var attachmentsConfig = config.GetSection("Communication:Chat:Attachments");
            var uploadSeconds = attachmentsConfig.GetValue<int?>("UploadLifetimeSeconds") ?? 0;
            var retentionDays = attachmentsConfig.GetValue<int?>("RetentionDays") ?? 0;
            var storage = services.GetService<IPrivateChatAttachmentStorage>();
            var scanner = services.GetService<IChatAttachmentMalwareScanner>();
            if (!policy.Enabled || uploadSeconds < 1 || retentionDays < 1 || storage is null || scanner is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            if (!Guid.TryParse(ctx.Request.Headers["Idempotency-Key"], out var idempotency) || idempotency == Guid.Empty)
                return Results.BadRequest(new { error = "invalid_attachment_request" });
            var rawType = ctx.Request.ContentType?.Split(';', 2)[0].Trim().ToLowerInvariant();
            var fileNameHeader = ctx.Request.Headers["X-File-Name"].ToString().Trim();
            var fileName = Path.GetFileName(fileNameHeader.Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 255 || fileName.Any(char.IsControl)
                || string.IsNullOrWhiteSpace(rawType))
                return Results.BadRequest(new { error = "invalid_attachment_request" });
            if (!policy.AllowedMediaTypes.Contains(rawType))
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            if (ctx.Request.ContentLength is { } declaredLength && declaredLength > policy.MaximumBytes)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

            var body = await ReadAttachmentBodyAsync(ctx.Request.Body, policy.MaximumBytes, ct);
            if (body is null) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            if (body.Length == 0) return Results.BadRequest(new { error = "invalid_attachment_request" });
            var detectedType = ChatAttachmentPolicy.DetectMediaType(body);
            if (!policy.AllowsUpload(body.LongLength, rawType, body))
                return Results.BadRequest(new { error = "attachment_content_rejected" });

            var contentHash = Convert.ToHexStringLower(SHA256.HashData(body));
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{fileName}\n{rawType}\n{contentHash}")));
            var proposedId = Guid.NewGuid();
            var uploadExpires = DateTimeOffset.UtcNow.AddSeconds(uploadSeconds);
            Guid attachmentId;
            try
            {
                var result = await store.InitiateChatAttachmentAsync(subject, parsed, conversationId,
                    actor.ModuleProfileId, proposedId, idempotency, fingerprint,
                    $"quarantine/{proposedId:N}", fileName, rawType, uploadExpires, ct);
                if (result is null) return Results.Conflict(new { error = "attachment_idempotency_conflict" });
                attachmentId = result.Value;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            var existing = await store.ReadChatAttachmentAsync(subject, parsed, conversationId,
                actor.ModuleProfileId, attachmentId, ct);
            if (existing is not null)
                return Results.Ok(new { attachmentId, state = "clean", mediaType = existing.DetectedMediaType,
                    byteLength = existing.ByteLength, expiresAtUtc = existing.RetentionUntilUtc });

            var privateKey = $"quarantine/{attachmentId:N}";
            var storedKey = await storage.StoreQuarantinedAsync(attachmentId, new MemoryStream(body, writable: false), ct);
            if (storedKey is null)
            {
                await store.CompleteChatAttachmentAsync(subject, parsed, conversationId, actor.ModuleProfileId,
                    attachmentId, detectedType, body.LongLength, contentHash, "unavailable", null, ct);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            if (!await store.MarkChatAttachmentQuarantinedAsync(subject, parsed, conversationId,
                actor.ModuleProfileId, attachmentId, ct))
            {
                await storage.DeleteAsync(privateKey, ct);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            ChatAttachmentScanState scan;
            try
            {
                scan = await scanner.ScanAsync(new MemoryStream(body, writable: false), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                await store.CompleteChatAttachmentAsync(subject, parsed, conversationId, actor.ModuleProfileId,
                    attachmentId, detectedType, body.LongLength, contentHash, "unavailable", null, ct);
                await storage.DeleteAsync(privateKey, ct);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            var scanState = scan switch
            {
                ChatAttachmentScanState.Clean => "clean",
                ChatAttachmentScanState.Rejected => "rejected",
                _ => "unavailable"
            };
            DateTimeOffset? retentionUntil = null;
            if (scanState == "clean")
            {
                try { retentionUntil = DateTimeOffset.UtcNow.AddDays(retentionDays); }
                catch (ArgumentOutOfRangeException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
            }
            var completed = await store.CompleteChatAttachmentAsync(subject, parsed, conversationId,
                actor.ModuleProfileId, attachmentId, detectedType, body.LongLength, contentHash,
                scanState, retentionUntil, ct);
            if (!completed)
            {
                var raced = await store.ReadChatAttachmentAsync(subject, parsed, conversationId,
                    actor.ModuleProfileId, attachmentId, ct);
                if (raced is not null)
                    return Results.Ok(new { attachmentId, state = "clean", mediaType = raced.DetectedMediaType,
                        byteLength = raced.ByteLength, expiresAtUtc = raced.RetentionUntilUtc });
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            if (scanState != "clean")
            {
                await storage.DeleteAsync(privateKey, ct);
                return scanState == "rejected"
                    ? Results.UnprocessableEntity(new { error = "attachment_scan_rejected" })
                    : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            return Results.Created($"/api/v1/communication/chat/conversations/{conversationId:D}/attachments/{attachmentId:D}",
                new { attachmentId, state = "clean", mediaType = detectedType,
                    byteLength = body.LongLength, expiresAtUtc = retentionUntil });
        });

        attachments.MapPost("/conversations/{conversationId:guid}/messages/{messageId:guid}/attachments/{attachmentId:guid}",
            async (Guid conversationId, Guid messageId, Guid attachmentId, string module, HttpContext ctx,
                ICurrentUser current, IOnboardingIdentity identity, IChatAccessAuthorizer auth,
                PostgresMessagingStore store, CancellationToken ct) =>
            {
                ctx.Response.Headers.CacheControl = "private, no-store";
                if (!IsConfirmedCaller(ctx, current, identity, out var subject)) return Results.Unauthorized();
                if (conversationId == Guid.Empty || messageId == Guid.Empty || attachmentId == Guid.Empty
                    || !TryParseChatModule(module, out var parsed)) return Results.BadRequest(new { error = "invalid_attachment_association" });
                var actor = await auth.AuthorizeConversationAsync(parsed, conversationId, ct);
                if (actor is null || actor.VerifiedSubjectId != subject) return Results.Forbid();
                return await store.AssociateChatAttachmentAsync(subject, parsed, conversationId,
                    actor.ModuleProfileId, messageId, attachmentId, ct)
                    ? Results.NoContent()
                    : Results.Conflict(new { error = "attachment_association_denied" });
            });

        attachments.MapGet("/conversations/{conversationId:guid}/attachments/{attachmentId:guid}",
            async (Guid conversationId, Guid attachmentId, string module, HttpContext ctx,
                ICurrentUser current, IOnboardingIdentity identity, IChatAccessAuthorizer auth,
                PostgresMessagingStore store, IConfiguration config, IServiceProvider services,
                CancellationToken ct) =>
            {
                ctx.Response.Headers.CacheControl = "private, no-store";
                ctx.Response.Headers.XContentTypeOptions = "nosniff";
                if (!IsConfirmedCaller(ctx, current, identity, out var subject)) return Results.Unauthorized();
                if (conversationId == Guid.Empty || attachmentId == Guid.Empty
                    || !TryParseChatModule(module, out var parsed)) return Results.BadRequest(new { error = "invalid_attachment_target" });
                var actor = await auth.AuthorizeConversationAsync(parsed, conversationId, ct);
                if (actor is null || actor.VerifiedSubjectId != subject) return Results.Forbid();
                if (!ChatAttachmentPolicyConfiguration.Read(config).Enabled
                    || services.GetService<IChatAttachmentMalwareScanner>() is null
                    || services.GetService<IPrivateChatAttachmentStorage>() is not { } storage)
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                var attachment = await store.ReadChatAttachmentAsync(subject, parsed, conversationId,
                    actor.ModuleProfileId, attachmentId, ct);
                if (attachment is null) return Results.NotFound();
                var stream = await storage.OpenAuthorizedReadAsync(attachment.PrivateObjectKey, ct);
                if (stream is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                return Results.File(stream, attachment.DetectedMediaType ?? "application/octet-stream",
                    attachment.OriginalFileName, enableRangeProcessing: false);
            });
    }

    private static async Task<byte[]?> ReadAttachmentBodyAsync(Stream body, long maximumBytes, CancellationToken cancellationToken)
    {
        await using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await body.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            if (buffer.Length + read > maximumBytes) return null;
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        return buffer.ToArray();
    }

    private static bool IsConfirmedCaller(
        HttpContext httpContext,
        ICurrentUser currentUser,
        IOnboardingIdentity onboardingIdentity,
        out Guid subject)
    {
        if (VerifiedUserSubject.GetId(httpContext.User) is { } sub &&
            sub != Guid.Empty &&
            currentUser.IsAuthenticated &&
            currentUser.UserId == sub &&
            onboardingIdentity.IsConfirmedFor(sub))
        {
            subject = sub;
            return true;
        }

        subject = Guid.Empty;
        return false;
    }

    private static bool TryParseChatModule(string? raw, out ChatModule module)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "learning":
                module = ChatModule.Learning;
                return true;
            case "hobbies":
                module = ChatModule.Hobbies;
                return true;
            case "social":
                module = ChatModule.Social;
                return true;
            default:
                module = default;
                return false;
        }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record CreateConversationHttpRequest(
        string Module,
        Guid ConversationId,
        Guid PeerProfileId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record CreateOrSyncGroupConversationHttpRequest(
        string Module,
        Guid ConversationId,
        Guid GroupId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record AppendChatMessageHttpRequest(
        string Module,
        Guid MessageId,
        string Text,
        string? MoodTone = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ChatMessageReceiptHttpRequest(
        string Module,
        bool Read);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record InitiateCallHttpRequest(
        string Module,
        Guid ConversationId,
        Guid CallId,
        Guid CalleeProfileId,
        string CallType);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record CallTransitionHttpRequest(
        string Module,
        long ExpectedVersion);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record CreateLiveStreamHttpRequest(string Module, Guid ConversationId, Guid IdempotencyKey);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record LiveStreamTargetHttpRequest(string Module, Guid ConversationId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record LiveStreamTransitionHttpRequest(string Module, Guid ConversationId, long ExpectedVersion);

    public sealed record IncomingCallsHttpResponse(IReadOnlyList<IncomingCallItem> Items, string? NextCursor);

    private sealed record ChatRuntimeOptions(bool ChatEnabled, bool RealtimeEnabled, bool CallingEnabled,
        bool LiveStreamingEnabled, bool ChatAttachmentsEnabled);
}

[Authorize]
public sealed class VerifiedChatHub(
    IChatAccessAuthorizer authorizer,
    PostgresMessagingStore store,
    IOnboardingIdentity onboardingIdentity,
    IConfiguration configuration) : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (!await IsCallerSessionValidAsync(Context.ConnectionAborted))
        {
            Context.Abort();
            return;
        }

        await base.OnConnectedAsync();
    }

    public async Task JoinConversation(string module, Guid conversationId)
    {
        await EnsureConfirmedSessionCallerAsync();
        if (!TryParse(module, out var parsedModule) || conversationId == Guid.Empty)
            throw new HubException("Invalid conversation target.");

        var actor = await AuthorizeOrRevokeAsync(parsedModule, conversationId);
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupKey(actor.Module, actor.ConversationId), Context.ConnectionAborted);
    }

    public async Task LeaveConversation(string module, Guid conversationId)
    {
        await EnsureConfirmedSessionCallerAsync();
        if (!TryParse(module, out var parsedModule) || conversationId == Guid.Empty)
            throw new HubException("Invalid conversation target.");

        await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupKey(parsedModule, conversationId), Context.ConnectionAborted);
    }

    public async Task NotifyTyping(string module, Guid conversationId)
    {
        await EnsureConfirmedSessionCallerAsync();
        if (!TryParse(module, out var parsedModule) || conversationId == Guid.Empty)
            throw new HubException("Invalid conversation target.");

        var actor = await AuthorizeOrRevokeAsync(parsedModule, conversationId);
        await Clients.OthersInGroup(GroupKey(parsedModule, conversationId))
            .SendAsync("TypingStarted", new
            {
                conversationId,
                module = module.Trim().ToLowerInvariant(),
                senderProfileId = actor.ModuleProfileId
            }, Context.ConnectionAborted);
    }

    public async Task StopTyping(string module, Guid conversationId)
    {
        await EnsureConfirmedSessionCallerAsync();
        if (!TryParse(module, out var parsedModule) || conversationId == Guid.Empty)
            throw new HubException("Invalid conversation target.");

        var actor = await AuthorizeOrRevokeAsync(parsedModule, conversationId);
        await Clients.OthersInGroup(GroupKey(parsedModule, conversationId))
            .SendAsync("TypingStopped", new
            {
                conversationId,
                module = module.Trim().ToLowerInvariant(),
                senderProfileId = actor.ModuleProfileId
            }, Context.ConnectionAborted);
    }

    public async Task UpdatePresence(string module, Guid conversationId, string status)
    {
        await EnsureConfirmedSessionCallerAsync();
        var normalized = status?.Trim().ToLowerInvariant();
        if (!TryParse(module, out var parsedModule) ||
            conversationId == Guid.Empty ||
            normalized is not ("online" or "away" or "offline"))
        {
            throw new HubException("Invalid presence update.");
        }

        var actor = await AuthorizeOrRevokeAsync(parsedModule, conversationId);
        await Clients.OthersInGroup(GroupKey(parsedModule, conversationId))
            .SendAsync("PresenceUpdated", new
            {
                conversationId,
                module = module.Trim().ToLowerInvariant(),
                profileId = actor.ModuleProfileId,
                status = normalized
            }, Context.ConnectionAborted);
    }

    public async Task<object> SyncConversation(string module, Guid conversationId, DateTimeOffset? beforeUtc = null, int limit = 50)
    {
        await EnsureConfirmedSessionCallerAsync();
        if (!TryParse(module, out var parsedModule) || conversationId == Guid.Empty)
            throw new HubException("Invalid conversation target.");

        var actor = await AuthorizeOrRevokeAsync(parsedModule, conversationId);
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupKey(actor.Module, actor.ConversationId), Context.ConnectionAborted);

        var items = await store.ReadMessagesBeforeAsync(
            actor.VerifiedSubjectId,
            parsedModule,
            conversationId,
            actor.ModuleProfileId,
            beforeUtc,
            Math.Clamp(limit, 1, 100),
            Context.ConnectionAborted);

        return items.Select(x => new
        {
            messageId = x.MessageId,
            conversationId = x.ConversationId,
            senderProfileId = x.SenderProfileId,
            text = x.Text,
            moodTone = x.MoodTone,
            createdAtUtc = x.CreatedAtUtc
        }).ToArray();
    }

    public async Task AcknowledgeMessageReceipt(string module, Guid conversationId, Guid messageId, bool read)
    {
        await EnsureConfirmedSessionCallerAsync();
        if (!TryParse(module, out var parsedModule) || conversationId == Guid.Empty || messageId == Guid.Empty)
            throw new HubException("Invalid receipt target.");

        var actor = await AuthorizeOrRevokeAsync(parsedModule, conversationId);
        var kind = read ? "read" : "delivered";
        var recorded = await store.RecordMessageReceiptAsync(
            actor.VerifiedSubjectId,
            parsedModule,
            conversationId,
            actor.ModuleProfileId,
            messageId,
            kind,
            Context.ConnectionAborted);
        if (!recorded)
            throw new HubException("Receipt acknowledgement denied.");

        await Clients.OthersInGroup(GroupKey(parsedModule, conversationId))
            .SendAsync("MessageReceiptUpdated", new
            {
                conversationId,
                messageId,
                module = module.Trim().ToLowerInvariant(),
                readerProfileId = actor.ModuleProfileId,
                receiptKind = kind
            }, Context.ConnectionAborted);
    }

    public async Task SendMessage(string module, Guid conversationId, string text, string? moodTone = null, Guid? clientMessageId = null)
    {
        await EnsureConfirmedSessionCallerAsync();
        if (!TryParse(module, out var parsedModule) || conversationId == Guid.Empty)
            throw new HubException("Invalid message target.");

        var actor = await AuthorizeOrRevokeAsync(parsedModule, conversationId);

        try
        {
            ChatTextMessageDraft.Create(parsedModule, conversationId, text, moodTone,
                SocialMoodToneVocabularyConfiguration.Read(configuration));
        }
        catch (ArgumentException ex)
        {
            throw new HubException(ex.Message);
        }

        var messageId = clientMessageId is { } cid && cid != Guid.Empty ? cid : Guid.NewGuid();
        var saved = await store.AppendMessageAsync(
            actor.VerifiedSubjectId,
            parsedModule,
            conversationId,
            actor.ModuleProfileId,
            messageId,
            text,
            moodTone,
            Context.ConnectionAborted,
            SocialMoodToneVocabularyConfiguration.Read(configuration)) ?? throw new HubException("Message persistence denied.");

        await Clients.Group(GroupKey(parsedModule, conversationId))
            .SendAsync("MessageCreated", new
            {
                messageId = saved.MessageId,
                conversationId = saved.ConversationId,
                module = module.Trim().ToLowerInvariant(),
                createdAtUtc = saved.CreatedAtUtc
            }, Context.ConnectionAborted);
    }

    private async Task<ChatAuthorizedActor> AuthorizeOrRevokeAsync(ChatModule module, Guid conversationId)
    {
        var actor = await authorizer.AuthorizeConversationAsync(module, conversationId, Context.ConnectionAborted);
        if (actor is not null)
            return actor;

        await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupKey(module, conversationId), CancellationToken.None);
        await Clients.Caller.SendAsync("ConversationAccessRevoked", new
        {
            module = module.ToString().ToLowerInvariant(),
            conversationId
        }, CancellationToken.None);

        throw new HubException("Conversation access denied.");
    }

    private async Task EnsureConfirmedSessionCallerAsync()
    {
        if (!await IsCallerSessionValidAsync(Context.ConnectionAborted))
        {
            Context.Abort();
            throw new HubException("Confirmed active session required.");
        }
    }

    private async Task<bool> IsCallerSessionValidAsync(CancellationToken cancellationToken)
    {
        if (VerifiedUserSubject.GetId(Context.User) is not { } subject
            || subject == Guid.Empty
            || !onboardingIdentity.IsConfirmedFor(subject))
        {
            return false;
        }

        var sessionReader = Context.GetHttpContext()?.RequestServices.GetService<IProviderCurrentSessionReader>();
        if (sessionReader is null)
            return false;

        var sessionClaim = Context.User?.FindFirst("session_id")?.Value;
        if (!Guid.TryParse(sessionClaim, out var sessionId) || sessionId == Guid.Empty)
            return false;

        try
        {
            var upstream = await sessionReader.ReadAsync(subject, sessionId, cancellationToken);
            return upstream is not null
                && upstream.Valid
                && upstream.Subject == subject
                && upstream.Session == sessionId
                && (upstream.ValidUntil is null || upstream.ValidUntil > DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    internal static string GroupKey(ChatModule module, Guid conversationId) => $"{module}:{conversationId:D}";

    // A best-effort invalidation hint after persistence. Never turn a committed
    // HTTP send into an ambiguous failure because realtime transport is down.
    internal static async Task NotifyPersistedMessageAsync(
        IClientProxy? target, StoredMessagingMessage saved,
        ILogger<VerifiedChatHub> logger, CancellationToken cancellationToken)
    {
        if (target is null) return;
        try
        {
            await target.SendAsync("MessageCreated", new
            {
                messageId = saved.MessageId,
                conversationId = saved.ConversationId,
                module = saved.Module.ToString().ToLowerInvariant(),
                createdAtUtc = saved.CreatedAtUtc
            }, cancellationToken);
        }
        catch (Exception)
        {
            // No message text, credentials, account or profile data in logs.
            logger.LogWarning("Persisted chat message realtime notification unavailable.");
        }
    }

    private static bool TryParse(string? raw, out ChatModule module) => raw?.Trim().ToLowerInvariant() switch
    {
        "learning" => Assign(ChatModule.Learning, out module),
        "hobbies" => Assign(ChatModule.Hobbies, out module),
        "social" => Assign(ChatModule.Social, out module),
        _ => AssignFail(out module)
    };

    private static bool Assign(ChatModule value, out ChatModule target)
    {
        target = value;
        return true;
    }

    private static bool AssignFail(out ChatModule target)
    {
        target = default;
        return false;
    }
}
