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
            [FromServices] PostgresAiSafetyReviewGateway gateway,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (moduleScope is not ("learning" or "hobbies" or "social"))
                return Results.BadRequest(new { error = "invalid_ai_safety_module_scope" });

            var mfa = httpContext.RequestServices.GetService<IAdminCurrentMfaEvidenceReader>();
            if (mfa is null || !await mfa.HasCurrentMfaAsync(subject, cancellationToken))
                return Results.Forbid();

            var modulePolicy = PolicyPrefix + moduleScope;
            if (!(await authorization.AuthorizeAsync(httpContext.User, null, modulePolicy)).Succeeded)
                return Results.Forbid();

            var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
            if (account is null)
                return Results.Forbid();

            var flags = await gateway.ListPendingFlagsAsync(account.Id, moduleScope, limit ?? 25, cancellationToken);

            // Re-verify MFA and module grant after async I/O before releasing minimized queue items.
            if (!await mfa.HasCurrentMfaAsync(subject, cancellationToken) ||
                !(await authorization.AuthorizeAsync(httpContext.User, null, modulePolicy)).Succeeded)
            {
                return Results.Forbid();
            }

            return Results.Ok(new { flags });
        });

        group.MapPost("/flags/{flagId:guid}/decisions", async (
            Guid flagId,
            AiSafetyHumanDecisionHttpRequest request,
            HttpContext httpContext,
            [FromServices] ICurrentUser currentUser,
            [FromServices] IOnboardingIdentity onboardingIdentity,
            [FromServices] IAuthorizationService authorization,
            [FromServices] IAccountRepository accounts,
            [FromServices] PostgresAiSafetyReviewGateway gateway,
            CancellationToken cancellationToken) =>
        {
            if (VerifiedUserSubject.GetId(httpContext.User) is not { } subject ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            if (flagId == Guid.Empty ||
                request is null ||
                request.DecisionId == Guid.Empty ||
                !AdminModuleScope.IsValid(request.ModuleScope) ||
                string.IsNullOrWhiteSpace(request.DecisionStatus))
            {
                return Results.BadRequest(new { error = "invalid_ai_safety_decision_request" });
            }

            var mfa = httpContext.RequestServices.GetService<IAdminCurrentMfaEvidenceReader>();
            if (mfa is null || !await mfa.HasCurrentMfaAsync(subject, cancellationToken))
                return Results.Forbid();

            var modulePolicy = PolicyPrefix + request.ModuleScope;
            var modAuth = await authorization.AuthorizeAsync(httpContext.User, null, modulePolicy);
            if (!modAuth.Succeeded)
                return Results.Forbid();

            var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
            if (account is null)
                return Results.Forbid();

            // Re-verify MFA and module grant immediately before persistence.
            if (!await mfa.HasCurrentMfaAsync(subject, cancellationToken) ||
                !(await authorization.AuthorizeAsync(httpContext.User, null, modulePolicy)).Succeeded)
            {
                return Results.Forbid();
            }

            var result = await gateway.RecordHumanDecisionAsync(
                flagId,
                account.Id,
                request.ModuleScope,
                request.DecisionId,
                request.DecisionStatus,
                cancellationToken);

            return result.Outcome switch
            {
                "Decided" => Results.Ok(new
                {
                    flagId = result.FlagId,
                    decisionStatus = result.DecisionStatus
                }),
                "Conflict" => Results.Conflict(new { error = "ai_safety_decision_conflict" }),
                "InvalidRequest" => Results.BadRequest(new { error = "invalid_ai_safety_decision_request" }),
                _ => Results.Forbid()
            };
        });

        return app;
    }

    public sealed record AiSafetyHumanDecisionHttpRequest(
        string ModuleScope,
        Guid DecisionId,
        string DecisionStatus);

    private sealed record AdminAiSafetyOptions(bool Enabled, bool IsDevelopment);
}
