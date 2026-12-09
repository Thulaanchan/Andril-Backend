using System.Text.Json.Serialization;
using Andril.API.Authentication;
using Andril.API.Integrations.RTC;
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
        if (!chatEnabled && !callingEnabled)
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

        if (callingEnabled)
        {
            LiveKitCallingClient.AddHttpClient(services, configuration);
            services.TryAddScoped<LiveKitCallingClient>();
        }

        services.AddSingleton(new ChatRuntimeOptions(chatEnabled, realtimeEnabled, callingEnabled));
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
            if (actor is null || module != ChatModule.Social || actor.DirectPeerProfileId != request.PeerProfileId)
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
                    cancellationToken);

                return saved is null
                    ? Results.Forbid()
                    : Results.Created($"/api/v1/communication/chat/conversations/{conversationId:D}/messages", new
                    {
                        messageId = saved.MessageId,
                        conversationId = saved.ConversationId,
                        module = request.Module,
                        text = saved.Text,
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
        if (!transitioned)
            return Results.Conflict(new { error = "call_transition_conflict" });

        if (closeRoom && liveKit.IsConfigured)
            await liveKit.CloseRoomAsync(session.RoomName, cancellationToken);

        return Results.Ok(new { callId, status = nextStatus, version = request.ExpectedVersion + 1 });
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

    public sealed record IncomingCallsHttpResponse(IReadOnlyList<IncomingCallItem> Items, string? NextCursor);

    private sealed record ChatRuntimeOptions(bool ChatEnabled, bool RealtimeEnabled, bool CallingEnabled);
}

[Authorize]
public sealed class VerifiedChatHub(
    IChatAccessAuthorizer authorizer,
    PostgresMessagingStore store,
    IOnboardingIdentity onboardingIdentity) : Hub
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
            ChatTextMessageDraft.Create(parsedModule, conversationId, text, moodTone);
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
            Context.ConnectionAborted) ?? throw new HubException("Message persistence denied.");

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

    private static string GroupKey(ChatModule module, Guid conversationId) => $"{module}:{conversationId:D}";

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
