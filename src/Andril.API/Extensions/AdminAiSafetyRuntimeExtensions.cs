using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.AI.Interfaces;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Moderation;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

/// <summary>
/// Opt-in runtime wiring for M6 AI Safety human-review administration (`B04-T10`).
/// Gated strictly behind `AiSafety:AdminReview:Enabled = true` (`false` by default).
/// Major sanctions require verified M2 human reviewer grants (`andril_moderation.authorize_reviewer`)
/// and verified MFA; ordinary admin grants never authorize human sanctions alone.
/// </summary>
public static class AdminAiSafetyRuntimeExtensions
{
    public const string ReviewPermission = "safety.ai.review";
    private const string PolicyPrefix = "AdminAiSafetyReview:";

    public static IServiceCollection AddVerifiedAdminAiSafetyRuntime(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("AiSafety:AdminReview:Enabled"))
            return services;

        var connectionString = configuration.GetConnectionString("AndrilAccounts");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("AI Safety admin review runtime requires ConnectionStrings:AndrilAccounts.");

        services.AddAdminModuleAuthorization();
        services.AddDbContext<SocialRuntimeDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_SocialRuntime", "andril_social")));

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<PostgresAiSafetyReviewGateway>();
        services.TryAddScoped<IAdminAiSafetyReviewStore>(sp =>
            sp.GetRequiredService<PostgresAiSafetyReviewGateway>());
        services.Replace(ServiceDescriptor.Scoped<IAiSafetyReviewGateway>(sp =>
            sp.GetRequiredService<PostgresAiSafetyReviewGateway>()));
        services.AddSingleton(new AdminAiSafetyOptions(true, isDevelopment));

        services.AddAuthorization(options =>
        {
            foreach (var scope in new[] { AdminModuleScope.Learning, AdminModuleScope.Hobbies, AdminModuleScope.Social })
            {
                AdminModulePermissionPolicyRegistration.AddModulePolicy(
                    options,
                    PolicyPrefix + scope,
                    ReviewPermission,
                    scope);
            }
        });

        return services;
    }

    public static WebApplication MapVerifiedAdminAiSafetyRuntime(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<AdminAiSafetyOptions>() is null)
            return app;

        var group = app.MapGroup("/api/v1/admin/ai-safety")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired());

        group.MapGet("/flags", async (
            string moduleScope,
            int? limit,
            HttpContext httpContext,
            [FromServices] ICurrentUser currentUser,
            [FromServices] IOnboardingIdentity onboardingIdentity,
            [FromServices] IAuthorizationService authorization,
            [FromServices] IAccountRepository accounts,
            [FromServices] IAdminAiSafetyReviewStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (moduleScope is not ("learning" or "hobbies" or "social"))
                return Results.BadRequest(new { error = "invalid_ai_safety_module_scope" });

            var (authFailure, subject, accountId) = await AuthorizeModuleReviewerAsync(
                httpContext, moduleScope, currentUser, onboardingIdentity, authorization, accounts, cancellationToken);
            if (authFailure is not null)
                return authFailure;

            var flags = await store.ListPendingFlagsAsync(accountId, moduleScope, limit ?? 25, cancellationToken);

            if (!await ReverifyModuleReviewerAsync(httpContext, subject, moduleScope, authorization, cancellationToken))
                return Results.Forbid();

            return Results.Ok(new { flags });
        });

        group.MapGet("/flags/{flagId:guid}", async (
            Guid flagId,
            string moduleScope,
            HttpContext httpContext,
            [FromServices] ICurrentUser currentUser,
            [FromServices] IOnboardingIdentity onboardingIdentity,
            [FromServices] IAuthorizationService authorization,
            [FromServices] IAccountRepository accounts,
            [FromServices] IAdminAiSafetyReviewStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (flagId == Guid.Empty || !AdminModuleScope.IsValid(moduleScope))
                return Results.BadRequest(new { error = "invalid_ai_safety_flag_lookup" });

            var (authFailure, subject, accountId) = await AuthorizeModuleReviewerAsync(
                httpContext, moduleScope, currentUser, onboardingIdentity, authorization, accounts, cancellationToken);
            if (authFailure is not null)
                return authFailure;

            var lookup = await store.GetFlagAsync(accountId, flagId, moduleScope, cancellationToken);

            if (!await ReverifyModuleReviewerAsync(httpContext, subject, moduleScope, authorization, cancellationToken))
                return Results.Forbid();

            return lookup.Outcome switch
            {
                "Found" when lookup.Flag is not null => Results.Ok(lookup.Flag),
                "NotFound" => Results.NotFound(new { error = "ai_safety_flag_not_found" }),
                "InvalidRequest" => Results.BadRequest(new { error = "invalid_ai_safety_flag_lookup" }),
                _ => Results.Forbid()
            };
        });

        group.MapPost("/flags/{flagId:guid}/decisions", async (
            Guid flagId,
            [FromBody] AiSafetyHumanDecisionHttpRequest? request,
            HttpContext httpContext,
            [FromServices] ICurrentUser currentUser,
            [FromServices] IOnboardingIdentity onboardingIdentity,
            [FromServices] IAuthorizationService authorization,
            [FromServices] IAccountRepository accounts,
            [FromServices] IAdminAiSafetyReviewStore store,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            var resolvedStatus = !string.IsNullOrWhiteSpace(request?.DecisionStatus)
                ? request.DecisionStatus
                : request?.Outcome;

            if (flagId == Guid.Empty ||
                request is null ||
                request.DecisionId == Guid.Empty ||
                !AdminModuleScope.IsValid(request.ModuleScope) ||
                string.IsNullOrWhiteSpace(resolvedStatus) ||
                (request.ExpectedRevision is not null && request.ExpectedRevision < 1))
            {
                return Results.BadRequest(new { error = "invalid_ai_safety_decision_request" });
            }

            if (httpContext.Request.Headers.TryGetValue("Idempotency-Key", out var idemRaw) &&
                (!Guid.TryParse(idemRaw.ToString(), out var idemKey) || idemKey != request.DecisionId))
            {
                return Results.BadRequest(new { error = "invalid_ai_safety_decision_request" });
            }

            var (authFailure, _, accountId) = await AuthorizeModuleReviewerAsync(
                httpContext, request.ModuleScope, currentUser, onboardingIdentity, authorization, accounts, cancellationToken);
            if (authFailure is not null)
                return authFailure;

            if (!await ReverifyModuleReviewerAsync(httpContext, subject, request.ModuleScope, authorization, cancellationToken))
                return Results.Forbid();

            var result = await store.RecordHumanDecisionAsync(
                flagId,
                accountId,
                request.ModuleScope,
                request.DecisionId,
                resolvedStatus.Trim(),
                request.ExpectedRevision,
                cancellationToken);

            return result.Outcome switch
            {
                "Decided" => Results.Ok(new
                {
                    flagId = result.FlagId,
                    moduleScope = request.ModuleScope,
                    decisionStatus = result.DecisionStatus,
                    decisionId = result.DecisionId ?? request.DecisionId,
                    revision = result.Revision,
                    decidedAtUtc = result.DecidedAtUtc
                }),
                "NotFound" => Results.NotFound(new { error = "ai_safety_flag_not_found" }),
                "Conflict" => Results.Conflict(new
                {
                    error = "ai_safety_decision_conflict",
                    currentRevision = result.Revision,
                    decisionStatus = result.DecisionStatus
                }),
                "InvalidRequest" => Results.BadRequest(new { error = "invalid_ai_safety_decision_request" }),
                _ => Results.Forbid()
            };
        });

        return app;
    }

    private static async Task<(IResult? Failure, Guid Subject, Guid AccountId)> AuthorizeModuleReviewerAsync(
        HttpContext httpContext,
        string moduleScope,
        ICurrentUser currentUser,
        IOnboardingIdentity onboardingIdentity,
        IAuthorizationService authorization,
        IAccountRepository accounts,
        CancellationToken cancellationToken)
    {
        if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
            !currentUser.IsAuthenticated ||
            currentUser.UserId != subject ||
            !onboardingIdentity.IsConfirmedFor(subject))
        {
            return (Results.Unauthorized(), Guid.Empty, Guid.Empty);
        }

        var mfa = httpContext.RequestServices.GetService<IAdminCurrentMfaEvidenceReader>();
        if (mfa is null || !await mfa.HasCurrentMfaAsync(subject, cancellationToken))
            return (Results.Forbid(), Guid.Empty, Guid.Empty);

        var modulePolicy = PolicyPrefix + moduleScope;
        if (!(await authorization.AuthorizeAsync(httpContext.User, null, modulePolicy)).Succeeded)
            return (Results.Forbid(), Guid.Empty, Guid.Empty);

        var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
        if (account is null)
            return (Results.Forbid(), Guid.Empty, Guid.Empty);

        return (null, subject, account.Id);
    }

    private static async Task<bool> ReverifyModuleReviewerAsync(
        HttpContext httpContext,
        Guid subject,
        string moduleScope,
        IAuthorizationService authorization,
        CancellationToken cancellationToken)
    {
        var mfa = httpContext.RequestServices.GetService<IAdminCurrentMfaEvidenceReader>();
        return mfa is not null
            && await mfa.HasCurrentMfaAsync(subject, cancellationToken)
            && (await authorization.AuthorizeAsync(httpContext.User, null, PolicyPrefix + moduleScope)).Succeeded;
    }

    public sealed record AiSafetyHumanDecisionHttpRequest(
        string ModuleScope,
        Guid DecisionId,
        string? DecisionStatus = null,
        string? Outcome = null,
        long? ExpectedRevision = null);

    private sealed record AdminAiSafetyOptions(bool Enabled, bool IsDevelopment);
}
