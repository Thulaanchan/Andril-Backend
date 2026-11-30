using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Services;
using Andril.AI.Tools;
using Andril.API.Integrations.AI;
using Microsoft.OpenApi;

namespace Andril.API.Extensions;

/// <summary>Explicit controlled-host publication. Never registers a provider, grants authority,
/// or enables production. Dependencies must be composed by the host; missing authority is 503.
/// Notice acknowledgement does not grant processing consent or transport permission.</summary>
public static class ControlledLearningAiEndpoints
{
    public const string Root = "/api/v1/ai/learning";

    public static IServiceCollection AddControlledLearningAiOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(options => options.AddDocumentTransformer((document, _, _) =>
        {
            const string scheme = "supabaseBearer";
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes[scheme] = new OpenApiSecurityScheme
                { Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT" };
            document.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(scheme, document)] = [] }];
            return Task.CompletedTask;
        }));
        return services;
    }

    public static IApplicationBuilder UseControlledLearningAiPrivacy(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments(Root, StringComparison.OrdinalIgnoreCase))
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.Pragma = "no-cache";
                return Task.CompletedTask;
            });
        await next(context);
    });

    public static IEndpointRouteBuilder MapControlledLearningAi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Root).RequireAuthorization().WithTags("Controlled Learning AI");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            context.HttpContext.Response.Headers.Pragma = "no-cache";
            try { return await next(context); }
            catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested) { throw; }
            catch (UnauthorizedAccessException) { return Closed(403); }
            catch (Exception) { return Closed(503); }
        });
        group.MapGet("/acknowledgement", (HttpContext c, CancellationToken ct) => Acknowledgement(c, null, false, ct))
            .Produces<AiNoticeResponse>().ProducesProblem(403).ProducesProblem(503);
        group.MapPost("/acknowledgement", (HttpContext c, AiNoticeAcknowledgementRequest request, CancellationToken ct) =>
            Acknowledgement(c, request, false, ct)).Produces<AiNoticeResponse>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(409).ProducesProblem(503);
        group.MapPost("/acknowledgement/revoke", (HttpContext c, AiNoticeRevocationRequest request, CancellationToken ct) =>
            Acknowledgement(c, new(request.OperationId, null, request.ExpectedRevision), true, ct))
            .Produces<AiNoticeResponse>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(409).ProducesProblem(503);
        group.MapPost("/tools/{tool}", Tool).Produces<LearningClassroomAiSearchResult>().Produces<LearningPartnerAiSearchResult>()
            .ProducesProblem(400).ProducesProblem(403).ProducesProblem(503);
        group.MapPost("/conversations/{conversationId:guid}/messages", Submit)
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(400).ProducesProblem(403).ProducesProblem(409).ProducesProblem(503);
        return endpoints;
    }

    private static async Task<IResult> Acknowledgement(HttpContext context, AiNoticeAcknowledgementRequest? request,
        bool revoke, CancellationToken ct)
    {
        if (request is not null && (request.OperationId == Guid.Empty ||
            (!revoke && string.IsNullOrWhiteSpace(request.ReviewedPolicyVersion)) ||
            request.ExpectedRevision is { } revision && (revision.Generation == Guid.Empty || revision.Version < 0))) return Closed(400);
        var authorization = context.RequestServices.GetService<IAiActorAuthorization>();
        var repository = context.RequestServices.GetService<IAiPrivacyAcknowledgementRepository>();
        if (authorization is null || repository is null) return Closed(503);
        var actor = await authorization.GetAuthorizedActorAsync(AiModule.Learning, ct);
        if (!Valid(actor)) return Closed(403);
        // Revocation/read must remain available without satisfying the processing-consent gate.
        var result = request is null ? await repository.ReadAsync(actor!, ct)
            : revoke ? await repository.RevokeAsync(actor!, request.OperationId, request.ExpectedRevision, ct)
            : await repository.AcknowledgeAsync(actor!, request.ReviewedPolicyVersion!, request.OperationId, request.ExpectedRevision, ct);
        ct.ThrowIfCancellationRequested();
        if (await authorization.GetAuthorizedActorAsync(AiModule.Learning, ct) != actor) return Closed(403);
        return result.Outcome switch
        {
            AiAcknowledgementOutcome.Available => Results.Ok(new AiNoticeResponse(result.State)),
            AiAcknowledgementOutcome.Saved when result.State is not null => Results.Ok(new AiNoticeResponse(result.State)),
            AiAcknowledgementOutcome.Denied => Closed(403),
            AiAcknowledgementOutcome.Conflict or AiAcknowledgementOutcome.CommitUnknown => Closed(409),
            _ => Closed(503)
        };
    }

    private static async Task<IResult> Tool(string tool, AiLearningToolRequest request, HttpContext context, CancellationToken ct)
    {
        var arguments = JsonSerializer.Serialize(new { query = request.Query });
        if (!AiLearningReadToolQuery.TryParse(AiModule.Learning, tool, arguments, out _)) return Closed(400);
        if (tool == "search_classrooms")
        {
            var adapter = context.RequestServices.GetService<LearningClassroomAiSearchAdapter>();
            if (adapter is null) return Closed(503);
            var result = await adapter.SearchAsync(AiModule.Learning, arguments, ct);
            ct.ThrowIfCancellationRequested();
            return result.Outcome switch
            {
                LearningClassroomAiSearchOutcome.Available => Results.Content(result.ToToolJson(), "application/json"),
                LearningClassroomAiSearchOutcome.Denied => Closed(403),
                LearningClassroomAiSearchOutcome.InvalidRequest => Closed(400),
                _ => Closed(503)
            };
        }
        var partners = context.RequestServices.GetService<LearningPartnerAiSearchAdapter>();
        if (partners is null) return Closed(503);
        var output = await partners.SearchAsync(AiModule.Learning, arguments, ct);
        ct.ThrowIfCancellationRequested();
        return output.Outcome switch
        {
            LearningPartnerAiSearchOutcome.Available => Results.Content(output.ToToolJson(), "application/json"),
            LearningPartnerAiSearchOutcome.Denied => Closed(403),
            LearningPartnerAiSearchOutcome.InvalidRequest => Closed(400),
            _ => Closed(503)
        };
    }

    private static async Task<IResult> Submit(Guid conversationId, AiChatSubmissionRequest request, HttpContext context, CancellationToken ct)
    {
        if (conversationId == Guid.Empty || request.Validate(new ValidationContext(request)).Any()) return Closed(400);
        var service = context.RequestServices.GetService<AiCoordinatedConversationResultService>();
        if (service is null) return Closed(503);
        var result = await service.ExecuteAsync(conversationId, request.OperationId, request.Text, ct);
        ct.ThrowIfCancellationRequested();
        // The service never releases provider text. A fresh authorized history read is separate.
        return result.Outcome switch
        {
            AiCoordinatedResultOutcome.Persisted => Results.NoContent(),
            AiCoordinatedResultOutcome.Denied => Closed(403),
            AiCoordinatedResultOutcome.InvalidRequest => Closed(400),
            AiCoordinatedResultOutcome.Conflict or AiCoordinatedResultOutcome.ReconciliationRequired => Closed(409),
            _ => Closed(503)
        };
    }

    private static bool Valid(AiAuthorizedActor? actor) => actor is { Module: AiModule.Learning }
        && actor.UserId != Guid.Empty && actor.ModuleProfileId != Guid.Empty;
    private static IResult Closed(int status) => Results.Problem(statusCode: status, title: "Learning AI operation unavailable.");
}

public sealed record AiNoticeResponse(AiAcknowledgementState? Acknowledgement)
{
    public override string ToString() => "AI notice response [private evidence omitted]";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AiNoticeAcknowledgementRequest(Guid OperationId, string? ReviewedPolicyVersion, AiAcknowledgementRevision? ExpectedRevision)
{
    public override string ToString() => "AI notice request [private references omitted]";
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AiNoticeRevocationRequest(Guid OperationId, AiAcknowledgementRevision? ExpectedRevision)
{
    public override string ToString() => "AI revocation request [private references omitted]";
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AiLearningToolRequest(string Query)
{
    public override string ToString() => "AI tool query [private text omitted]";
}
