using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.AI.Services;
using Andril.API.Integrations.AI;
using Andril.Common.Accounts.Profiles;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.AI;
using Andril.Shared.Authentication;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

/// <summary>Default-off, read-only production composition. No admission, provider or consent
/// substitute. An authoritative privacy implementation must be supplied separately.</summary>
public static class LearningAiHistoryRuntimeExtensions
{
    private sealed record Enabled;
    public static IServiceCollection AddVerifiedLearningAiHistory(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Learning:AiHistory:Enabled")) return services;
        var role = configuration["Learning:AiHistory:RuntimeRole"];
        if (string.IsNullOrWhiteSpace(role)) throw new InvalidOperationException("AI history requires a restricted read-only runtime role.");
        if (!services.Any(d => d.ServiceType == typeof(IAiPrivacyNoticeGate)))
            throw new InvalidOperationException("AI history requires authoritative current processing/privacy evidence.");
        services.AddSingleton(new Enabled());
        services.TryAddScoped<IAiModuleProfileAccessReader, CurrentLearningAiModuleProfileAccessReader>();
        services.TryAddScoped<IAiActorAuthorization, AccountBackedAiActorAuthorization>();
        services.TryAddScoped<AiPrivacyNoticeGuard>();
        services.AddScoped<IAiPrivateHistoryRepository>(sp =>
        {
            if (sp.GetRequiredService<IAiPrivacyNoticeGate>() is DenyAllAiPrivacyNoticeGate)
                throw new InvalidOperationException("AI history privacy authority is unavailable.");
            return LearningAiHistoryPersistence.Create(sp.GetRequiredService<AccountsDbContext>(), sp.GetRequiredService<ICurrentUser>(),
                sp.GetRequiredService<IPrivateProfileService>(), role, sp.GetService<TimeProvider>());
        });
        return services;
    }

    public static WebApplication MapVerifiedLearningAiHistory(this WebApplication app)
    {
        if (app.Services.GetService<Enabled>() is not null) app.MapControlledLearningAiHistory();
        return app;
    }

    public static IEndpointRouteBuilder MapControlledLearningAiHistory(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(ControlledLearningAiEndpoints.Root + "/conversations").RequireAuthorization()
            .WithTags("Private Learning AI history");
        group.MapGet("", (int limit, HttpContext c, CancellationToken ct) => Read(c, null, limit, false, false, ct))
            .Produces<AiHistoryPage<AiConversationSummary>>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(503);
        group.MapGet("/{conversationId:guid}", (Guid conversationId, HttpContext c, CancellationToken ct) => Read(c, conversationId, 1, false, true, ct))
            .Produces<AiConversationSummary>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(503);
        group.MapGet("/{conversationId:guid}/messages", (Guid conversationId, int limit, HttpContext c, CancellationToken ct) => Read(c, conversationId, limit, true, false, ct))
            .Produces<AiHistoryPage<AiHistoryMessage>>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(503);
        return endpoints;
    }

    private static async Task<IResult> Read(HttpContext context, Guid? id, int limit, bool messages, bool single, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store"; context.Response.Headers.Pragma = "no-cache";
        if (id == Guid.Empty || limit is < 1 or > AiConversationReadPolicy.MaxReadLimit) return Closed(400);
        try
        {
            var privacy = context.RequestServices.GetService<AiPrivacyNoticeGuard>();
            var repository = context.RequestServices.GetService<IAiPrivateHistoryRepository>();
            if (privacy is null || repository is null) return Closed(503);
            var actor = await privacy.RequireSatisfiedAsync(Andril.AI.ChatBox.AiModule.Learning, ct);
            var result = await repository.ReadAsync(actor, id, limit, messages, ct);
            ct.ThrowIfCancellationRequested();
            await privacy.RequireSameActorSatisfiedAsync(actor, ct);
            if (result.Outcome != AiPrivateHistoryOutcome.Available)
                return Closed(result.Outcome == AiPrivateHistoryOutcome.Denied ? 403 : 503);
            if (messages) return result.Messages is null ? Closed(503) : Results.Ok(result.Messages);
            if (result.Conversations is null) return Closed(503);
            return single ? result.Conversations.Items.Count == 1 ? Results.Ok(result.Conversations.Items[0]) : Closed(403)
                : Results.Ok(result.Conversations);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (UnauthorizedAccessException) { return Closed(403); }
        catch (Exception) { return Closed(503); }
    }
    private static IResult Closed(int status) => Results.Problem(statusCode: status, title: "Private AI history unavailable.");
}
