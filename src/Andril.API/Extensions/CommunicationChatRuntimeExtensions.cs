using Andril.API.Authentication;
using Andril.API.Integrations.RTC;
using Andril.Common.Accounts.Onboarding;
using Andril.Communication.Chat;
using Andril.Communication.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Communication;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

/// <summary>
/// Opt-in persistent Chat, fail-closed MoodTone enforcement, and SignalR realtime hub runtime
/// (`B03-T26` & `B03-T27`). Gated strictly behind `Communication:Chat:Enabled = true` and
/// `Communication:Chat:RealtimeEnabled = true` (`false` by default).
/// Keeps `ChatDbContext` untouched and Calling/LiveKit fail-closed when unconfigured (`B03-T29`).
/// </summary>
public static class CommunicationChatRuntimeExtensions
{
    public static IServiceCollection AddVerifiedCommunicationChatRuntime(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Communication:Chat:Enabled"))
            return services;

        var connectionString = configuration.GetConnectionString("AndrilAccounts");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Persistent Chat runtime requires ConnectionStrings:AndrilAccounts.");

        var realtimeEnabled = configuration.GetValue<bool>("Communication:Chat:RealtimeEnabled");

        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpContextAccessor();
        services.TryAddScoped<Andril.Shared.Authentication.ICurrentUser, Andril.API.Authentication.HttpCurrentUser>();
        services.TryAddScoped<Andril.Common.Accounts.Onboarding.IOnboardingIdentity, Andril.API.Authentication.OnboardingIdentity>();
        services.AddDbContext<MessagingStoreDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Messaging", "andril_chat")));
        services.TryAddScoped<PostgresMessagingStore>();
        services.AddCommunicationAuthorizationAdapter();

        if (realtimeEnabled)
        {
            services.AddSignalR(options => options.EnableDetailedErrors = false);
        }

        services.AddSingleton(new ChatRuntimeOptions(realtimeEnabled));
        return services;
    }

    public static WebApplication MapVerifiedCommunicationChatRuntime(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var options = app.Services.GetService<ChatRuntimeOptions>();
        if (options is null)
            return app;

        var group = app.MapGroup("/api/v1/communication/chat")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired());

        group.MapPost("/conversations", async (
            CreateConversationHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (request is null ||
                request.ConversationId == Guid.Empty ||
                request.PeerProfileId == Guid.Empty ||
                !TryParseChatModule(request.Module, out var module))
            {
                return Results.BadRequest(new { error = "invalid_chat_conversation_request" });
            }

            var actor = await authorizer.AuthorizeConversationAsync(module, request.ConversationId, cancellationToken);
            // Only the peer resolved from the active Social match may be persisted.
            // Group persistence still awaits its separate canonical membership bridge.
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
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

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
            int? limit,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IChatAccessAuthorizer authorizer,
            PostgresMessagingStore store,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (conversationId == Guid.Empty || !TryParseChatModule(module, out var parsedModule))
                return Results.BadRequest(new { error = "invalid_chat_query" });

            var actor = await authorizer.AuthorizeConversationAsync(parsedModule, conversationId, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            var boundedLimit = Math.Clamp(limit ?? 50, 1, 100);
            var items = await store.ReadMessagesAsync(
                subject,
                parsedModule,
                conversationId,
                actor.ModuleProfileId,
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
            Guid conversationId, Guid messageId, ChatReceiptHttpRequest request,
            HttpContext context, ICurrentUser currentUser, IOnboardingIdentity identity,
            IChatAccessAuthorizer authorizer, PostgresMessagingStore store, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (VerifiedUserSubject.GetId(context.User) is not { } subject
                || !currentUser.IsAuthenticated || currentUser.UserId != subject || !identity.IsConfirmedFor(subject))
                return Results.Unauthorized();
            if (request is null || conversationId == Guid.Empty || messageId == Guid.Empty
                || !TryParseChatModule(request.Module, out var module))
                return Results.BadRequest(new { error = "invalid_chat_receipt_request" });
            var actor = await authorizer.AuthorizeConversationAsync(module, conversationId, cancellationToken);
            if (actor is null)
                return Results.Forbid();
            return await store.RecordReceiptAsync(subject, module, conversationId, actor.ModuleProfileId,
                messageId, request.Read, cancellationToken)
                ? Results.NoContent() : Results.Forbid();
        });

        group.MapGet("/conversations/{conversationId:guid}/messages/{messageId:guid}/receipts", async (
            Guid conversationId, Guid messageId, string module,
            HttpContext context, ICurrentUser currentUser, IOnboardingIdentity identity,
            IChatAccessAuthorizer authorizer, PostgresMessagingStore store, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (VerifiedUserSubject.GetId(context.User) is not { } subject
                || !currentUser.IsAuthenticated || currentUser.UserId != subject || !identity.IsConfirmedFor(subject))
                return Results.Unauthorized();
            if (conversationId == Guid.Empty || messageId == Guid.Empty || !TryParseChatModule(module, out var parsedModule))
                return Results.BadRequest(new { error = "invalid_chat_receipt_query" });
            var actor = await authorizer.AuthorizeConversationAsync(parsedModule, conversationId, cancellationToken);
            if (actor is null)
                return Results.Forbid();
            return Results.Ok(await store.ReadReceiptsAsync(subject, parsedModule, conversationId,
                actor.ModuleProfileId, messageId, cancellationToken));
        });

        if (options.RealtimeEnabled)
        {
            app.MapHub<VerifiedChatHub>("/hubs/chat")
                .RequireAuthorization()
                .WithMetadata(new ConfirmedIdentityRequired());
        }

        return app;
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

    public sealed record CreateConversationHttpRequest(
        string Module,
        Guid ConversationId,
        Guid PeerProfileId);

    public sealed record ChatReceiptHttpRequest(string Module, bool Read);

    public sealed record AppendChatMessageHttpRequest(
        string Module,
        Guid MessageId,
        string Text,
        string? MoodTone = null);

    private sealed record ChatRuntimeOptions(bool RealtimeEnabled);
}

[Authorize]
public sealed class VerifiedChatHub(
    IChatAccessAuthorizer authorizer,
    PostgresMessagingStore store,
    IOnboardingIdentity onboardingIdentity) : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (VerifiedUserSubject.GetId(Context.User) is not { } subject
            || subject == Guid.Empty
            || !onboardingIdentity.IsConfirmedFor(subject))
        {
            Context.Abort();
            return;
        }

        await base.OnConnectedAsync();
    }

    public async Task JoinConversation(string module, Guid conversationId)
    {
        EnsureConfirmedCaller();
        if (!TryParse(module, out var parsedModule) || conversationId == Guid.Empty)
            throw new HubException("Invalid conversation target.");

        var actor = await authorizer.AuthorizeConversationAsync(parsedModule, conversationId, Context.ConnectionAborted)
            ?? throw new HubException("Conversation access denied.");

        await Groups.AddToGroupAsync(Context.ConnectionId, GroupKey(actor.Module, actor.ConversationId), Context.ConnectionAborted);
    }

    public async Task LeaveConversation(string module, Guid conversationId)
    {
        EnsureConfirmedCaller();
        if (!TryParse(module, out var parsedModule) || conversationId == Guid.Empty)
            throw new HubException("Invalid conversation target.");

        await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupKey(parsedModule, conversationId), Context.ConnectionAborted);
    }

    public async Task NotifyTyping(string module, Guid conversationId)
    {
        EnsureConfirmedCaller();
        if (!TryParse(module, out var parsedModule) || conversationId == Guid.Empty)
            throw new HubException("Invalid conversation target.");

        var actor = await authorizer.AuthorizeConversationAsync(parsedModule, conversationId, Context.ConnectionAborted)
            ?? throw new HubException("Conversation access denied.");

        await Clients.OthersInGroup(GroupKey(parsedModule, conversationId))
            .SendAsync("TypingStarted", new
            {
                conversationId,
                module = module.Trim().ToLowerInvariant(),
                senderProfileId = actor.ModuleProfileId
            }, Context.ConnectionAborted);
    }

    public async Task SendMessage(string module, Guid conversationId, string text, string? moodTone = null)
    {
        EnsureConfirmedCaller();
        if (!TryParse(module, out var parsedModule) || conversationId == Guid.Empty)
            throw new HubException("Invalid message target.");

        var actor = await authorizer.AuthorizeConversationAsync(parsedModule, conversationId, Context.ConnectionAborted)
            ?? throw new HubException("Message dispatch denied.");

        try
        {
            ChatTextMessageDraft.Create(parsedModule, conversationId, text, moodTone);
        }
        catch (ArgumentException ex)
        {
            throw new HubException(ex.Message);
        }

        var saved = await store.AppendMessageAsync(
            actor.VerifiedSubjectId,
            parsedModule,
            conversationId,
            actor.ModuleProfileId,
            Guid.NewGuid(),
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

    private void EnsureConfirmedCaller()
    {
        if (VerifiedUserSubject.GetId(Context.User) is not { } subject
            || subject == Guid.Empty
            || !onboardingIdentity.IsConfirmedFor(subject))
        {
            throw new HubException("Confirmed account identity required.");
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
