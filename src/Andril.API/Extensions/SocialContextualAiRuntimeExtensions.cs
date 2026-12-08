using Andril.API.Authorization.Social;
using Andril.Persistence.Repositories.Economy.Authority;
using System.Security.Claims;
using Andril.API.Authentication;
using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.AI.Recommendations;
using Andril.AI.Providers;
using Andril.AI.Services;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.AI;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

/// <summary>
/// Opt-in Social Contextual AI consent and revocation runtime (`B03-T25`).
/// Gated strictly behind `Social:ContextualAi:Enabled = true` (false by default).
/// Fails closed via `UnavailableAiProviderDispatchBoundary` when no live LLM dispatch grant exists,
/// and exposes zero AI Document Discovery capabilities.
/// </summary>
public static class SocialContextualAiRuntimeExtensions
{
    public static IServiceCollection AddVerifiedSocialContextualAiRuntime(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Social:ContextualAi:Enabled"))
            return services;

        if (!configuration.GetValue<bool>("SocialMatching:EnablePersistence"))
            throw new InvalidOperationException("Social contextual AI requires SocialMatching:EnablePersistence to be true.");

        var runtimeRole = configuration["SocialQuestionnaire:RuntimeRole"] ?? configuration["SocialMatching:RuntimeRole"];
        if (string.IsNullOrWhiteSpace(runtimeRole))
            throw new InvalidOperationException("Social contextual AI requires a configured restricted runtime database role.");

        var selfContext = configuration.GetValue<bool>("Social:ContextualAi:EnableSelfContextOwnership");
        services.AddHttpContextAccessor();
        var mockProvider = selfContext &&
            configuration.GetValue<bool>("Social:ContextualAi:EnableMockProvider");
        services.AddSingleton(new SocialContextualAiRuntimeOptions(runtimeRole, selfContext, mockProvider));
        if (mockProvider) services.TryAddScoped<MockAiResponseProvider>();
        if (selfContext)
        {
            services.TryAddScoped<SocialContextualSessionAuthority>(sp => new(
                sp.GetRequiredService<ICurrentUser>(), sp.GetRequiredService<IOnboardingIdentity>(),
                sp.GetRequiredService<IHttpContextAccessor>(), sp.GetService<TimeProvider>() ?? TimeProvider.System,
                sp.GetService<IProviderCurrentSessionReader>()));
            services.TryAddScoped<PostgresSocialContextualConversationOwnership>(sp => new(
                sp.GetRequiredService<ICurrentUser>(), sp.GetRequiredService<SocialContextualSessionAuthority>()));
            services.TryAddScoped<ISocialConsentEvidenceSource>(sp =>
                sp.GetRequiredService<PostgresSocialContextualConversationOwnership>());
        }
        services.AddHostedService<SocialContextualAiPrivilegeCheck>();

        // Self-context has no approved provider admission or content disclosure path.
        // Keep external transport unavailable even if a shared AI key is configured.
        if (!selfContext)
            Andril.API.Integrations.AI.AiProviderReadinessInspector.AddVerifiedAiProviderHttpClient(services, configuration);
        if (!selfContext && Andril.API.Integrations.AI.AiProviderReadinessInspector.Inspect(configuration).Configured)
        {
            services.TryAddScoped<IAiProviderDispatchBoundary, Andril.API.Integrations.AI.SocialContextualAiDispatchBoundary>();
            services.TryAddScoped<IAiContextualRecommendationGenerator, Andril.API.Integrations.AI.OpenAiSocialContextualRecommendationGenerator>();
        }
        else
        {
            services.TryAddScoped<IAiProviderDispatchBoundary, UnavailableAiProviderDispatchBoundary>();
            services.TryAddScoped<IAiContextualRecommendationGenerator, FailClosedSocialContextualRecommendationGenerator>();
        }
        services.TryAddScoped<IAiActorAuthorization, PostgresSocialContextualAiActorAuthorization>();
        services.TryAddScoped<IAiPrivacyNoticeGate, SocialContextualAiPrivacyNoticeGate>();
        services.TryAddScoped<ISocialConsentTransactionAuthority>(sp =>
        {
            var accessor = sp.GetService<IHttpContextAccessor>();
            // Existing explicit fixture/owner registration is preserved. No source is installed by default.
            var evidence = sp.GetService<ISocialConsentRuntimeEvidence>();
            if (evidence is null && sp.GetService<ISocialConsentEvidenceSource>() is { } source)
            {
                var session = new SocialContextualSessionAuthority(sp.GetRequiredService<ICurrentUser>(),
                    sp.GetRequiredService<IOnboardingIdentity>(), sp.GetRequiredService<IHttpContextAccessor>(),
                    sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetService<IProviderCurrentSessionReader>());
                evidence = new SocialConsentRuntimeEvidenceAdapter(session, source);
            }
            return new PostgresSocialConsentTransactionAuthority(
                sp.GetRequiredService<ICurrentUser>(),
                () =>
                {
                    var user = accessor?.HttpContext?.User;
                    if (user is null) return null;
                    var sessions = user.FindAll("session_id").ToArray();
                    return sessions.Length == 1 &&
                           Guid.TryParse(sessions[0].Value, out var sessionEpoch) &&
                           sessionEpoch != Guid.Empty
                        ? sessionEpoch
                        : null;
                }, evidence, useSelfContextOwnership: selfContext);
        });
        services.TryAddScoped<IAiContextualConsentRepository>(sp =>
            new PostgresSocialContextualConsentRepository(
                sp.GetRequiredService<DbContextOptions<SocialDbContext>>(),
                sp.GetRequiredService<ISocialConsentTransactionAuthority>(), functionOnlySelfContext: selfContext));
        services.AddSocialContextualAiServices();

        return services;
    }

    public static WebApplication MapVerifiedSocialContextualAiRuntime(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var runtime = app.Services.GetService<SocialContextualAiRuntimeOptions>();
        if (runtime is null) return app;

        var group = app.MapGroup("/api/v1/social/ai/contextual")
            .RequireAuthorization();

        if (runtime.SelfContext)
            SocialContextualAcquisitionEndpoints.Map(group, runtime.MockProvider);

        group.MapPost("/consent/apply", async (
            ContextualConsentApplyHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAiActorAuthorization authorization,
            AiContextualConsentService consentService,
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

            var actor = await authorization.GetAuthorizedActorAsync(AiModule.Social, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            if (request is null ||
                request.ConversationId == Guid.Empty ||
                request.OperationId == Guid.Empty ||
                request.RequestId == Guid.Empty ||
                request.SessionEpoch == Guid.Empty ||
                request.ModuleEpoch == Guid.Empty ||
                string.IsNullOrWhiteSpace(request.Action))
            {
                return Results.BadRequest(new { error = "invalid_contextual_consent_request" });
            }

            var reference = new AiConsentReference(
                new AiOperationReference(actor, request.ConversationId, request.OperationId),
                new AiConsentPurpose(
                    PostgresSocialConsentTransactionAuthority.DefaultPurposeId,
                    PostgresSocialConsentTransactionAuthority.DefaultPurposeVersion,
                    PostgresSocialConsentTransactionAuthority.DefaultScopeId),
                request.SessionEpoch,
                request.ModuleEpoch);

            AiConsentRequest consentRequest;
            switch (request.Action.Trim().ToLowerInvariant())
            {
                case "offer":
                    consentRequest = new AiConsentOfferRequest(reference, request.RequestId, request.EvidenceId);
                    break;
                case "allow":
                    if (request.OfferRevision is not Guid allowOffer || allowOffer == Guid.Empty ||
                        request.EvidenceId is not Guid allowEvidence || allowEvidence == Guid.Empty)
                        return Results.BadRequest(new { error = "invalid_contextual_consent_request" });
                    consentRequest = new AiConsentDecisionRequest(reference, request.RequestId, allowOffer, AiConsentDecision.Allow, allowEvidence);
                    break;
                case "not_now":
                    if (request.OfferRevision is not Guid declineOffer || declineOffer == Guid.Empty ||
                        request.EvidenceId is not Guid declineEvidence || declineEvidence == Guid.Empty)
                        return Results.BadRequest(new { error = "invalid_contextual_consent_request" });
                    consentRequest = new AiConsentDecisionRequest(reference, request.RequestId, declineOffer, AiConsentDecision.NotNow, declineEvidence);
                    break;
                case "withdraw":
                    consentRequest = new AiConsentWithdrawalRequest(reference, request.RequestId);
                    break;
                default:
                    return Results.BadRequest(new { error = "unsupported_contextual_consent_action" });
            }

            try
            {
                var result = await consentService.ApplyAsync(consentRequest, cancellationToken);
                return Results.Ok(new
                {
                    outcome = result.Outcome.ToString(),
                    state = result.Snapshot?.State.ToString(),
                    revision = result.Snapshot?.Revision
                });
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or ProfileAccessDeniedException)
            {
                return Results.Forbid();
            }
        });

        group.MapPost("/consent/status", async (
            ContextualConsentStatusHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAiActorAuthorization authorization,
            AiContextualConsentService consentService,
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

            var actor = await authorization.GetAuthorizedActorAsync(AiModule.Social, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            if (request is null ||
                request.ConversationId == Guid.Empty ||
                request.OperationId == Guid.Empty ||
                request.SessionEpoch == Guid.Empty ||
                request.ModuleEpoch == Guid.Empty)
            {
                return Results.BadRequest(new { error = "invalid_contextual_consent_request" });
            }

            var reference = new AiConsentReference(
                new AiOperationReference(actor, request.ConversationId, request.OperationId),
                new AiConsentPurpose(
                    PostgresSocialConsentTransactionAuthority.DefaultPurposeId,
                    PostgresSocialConsentTransactionAuthority.DefaultPurposeVersion,
                    PostgresSocialConsentTransactionAuthority.DefaultScopeId),
                request.SessionEpoch,
                request.ModuleEpoch);

            try
            {
                var result = await consentService.ReadStatusAsync(reference, cancellationToken);
                return Results.Ok(new
                {
                    outcome = result.Outcome.ToString(),
                    state = result.Snapshot?.State.ToString(),
                    revision = result.Snapshot?.Revision
                });
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or ProfileAccessDeniedException)
            {
                return Results.Forbid();
            }
        });

        group.MapPost("/recommendations/evaluate", async (
            ContextualRecommendationEvaluateHttpRequest request,
            HttpContext httpContext,
            ICurrentUser currentUser,
            IOnboardingIdentity onboardingIdentity,
            IAiActorAuthorization authorization,
            AiContextualRecommendationService recommendations,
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

            var actor = await authorization.GetAuthorizedActorAsync(AiModule.Social, cancellationToken);
            if (actor is null)
                return Results.Forbid();

            if (request is null ||
                request.ConversationId == Guid.Empty ||
                request.OperationId == Guid.Empty ||
                request.SessionEpoch == Guid.Empty ||
                request.ModuleEpoch == Guid.Empty ||
                request.ConsentRevision == Guid.Empty ||
                request.AttemptId == Guid.Empty)
            {
                return Results.BadRequest(new { error = "invalid_contextual_recommendation_request" });
            }

            // Self-context is currently approved for consent metadata only. Do not
            // enter the recommendation service on the strength of a client-supplied
            // attempt, even when the shared Learning provider is configured.
            if (runtime.SelfContext)
                return Results.Forbid();

            var pending = new AiConsentPendingReference(
                new AiConsentReference(
                    new AiOperationReference(actor, request.ConversationId, request.OperationId),
                    new AiConsentPurpose(
                        PostgresSocialConsentTransactionAuthority.DefaultPurposeId,
                        PostgresSocialConsentTransactionAuthority.DefaultPurposeVersion,
                        PostgresSocialConsentTransactionAuthority.DefaultScopeId),
                    request.SessionEpoch,
                    request.ModuleEpoch),
                request.ConsentRevision,
                request.AttemptId);

            try
            {
                var result = await recommendations.ProcessRecommendationAsync(pending, AiModule.Social, cancellationToken);
                return Results.Ok(new
                {
                    delivered = result.IsDelivered,
                    suppressed = result.IsSuppressed
                });
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or ProfileAccessDeniedException)
            {
                return Results.Forbid();
            }
            catch (InvalidOperationException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        });

        return app;
    }

    public sealed record ContextualConsentApplyHttpRequest(
        string Action,
        Guid ConversationId,
        Guid OperationId,
        Guid RequestId,
        Guid SessionEpoch,
        Guid ModuleEpoch,
        Guid? OfferRevision = null,
        Guid? EvidenceId = null);

    public sealed record ContextualConsentStatusHttpRequest(
        Guid ConversationId,
        Guid OperationId,
        Guid SessionEpoch,
        Guid ModuleEpoch);

    public sealed record ContextualRecommendationEvaluateHttpRequest(
        Guid ConversationId,
        Guid OperationId,
        Guid SessionEpoch,
        Guid ModuleEpoch,
        Guid ConsentRevision,
        Guid AttemptId);

    private sealed record SocialContextualAiRuntimeOptions(string Role, bool SelfContext, bool MockProvider);

    private sealed class PostgresSocialContextualAiActorAuthorization(
        ICurrentUser currentUser,
        IOnboardingIdentity onboardingIdentity,
        IPrivateProfileService profiles,
        SocialDbContext socialDb,
        SocialContextualAiRuntimeOptions runtime,
        IAccountRepository accounts,
        IHttpContextAccessor accessor,
        SocialContextualSessionAuthority? sessions = null)
        : IAiActorAuthorization
    {
        public async Task<AiAuthorizedActor?> GetAuthorizedActorAsync(
            AiModule module,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (module != AiModule.Social)
                return null;

            if (!currentUser.IsAuthenticated ||
                currentUser.UserId is not Guid subject ||
                subject == Guid.Empty ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                return null;
            }

            var profile = await profiles.GetAsync("social", cancellationToken);
            if (profile is null || profile.ProfileId == Guid.Empty)
                return null;

            if (runtime.SelfContext)
            {
                if (sessions is null || accessor.HttpContext is not { } context ||
                    !AccountSessionRuntimeExtensions.TryReadSessionClaims(context, currentUser,
                        onboardingIdentity, TimeProvider.System, out var boundSubject, out var sessionId, out _) ||
                    boundSubject != subject) return null;
                var account = await accounts.FindBySubjectAsync(subject, cancellationToken);
                if (account is null || account.Id == Guid.Empty || account.SupabaseUserId != subject) return null;
                await using var tx = await socialDb.Database.BeginTransactionAsync(cancellationToken);
                await socialDb.Database.ExecuteSqlRawAsync("SELECT andril_social.social_safety_lock()", cancellationToken);
                if (!await sessions.VerifyAsync(socialDb, account.Id, sessionId, cancellationToken)) return null;
                var epoch = await socialDb.Database.SqlQuery<Guid?>($"""
                    SELECT andril_social_ai.read_self_context_actor_epoch({subject}, {account.Id},
                        {profile.ProfileId}, {sessionId}) AS "Value"
                    """).SingleAsync(cancellationToken);
                await tx.RollbackAsync(cancellationToken);
                return epoch is Guid verified && verified != Guid.Empty
                    ? new AiAuthorizedActor(account.Id, profile.ProfileId, AiModule.Social) : null;
            }

            var row = await socialDb.Database.SqlQuery<ActorEligibilityRow>($"""
                SELECT account_id AS "AccountId",
                    profile_id AS "ProfileId",
                    module_epoch AS "ModuleEpoch",
                    is_adult AS "IsAdult",
                    is_opted_in AS "IsOptedIn",
                    is_active AS "IsActive",
                    is_restricted AS "IsRestricted",
                    is_owner_active AS "IsOwnerActive"
                FROM andril_social_ai.read_social_contextual_actor_state({subject})
                """).SingleOrDefaultAsync(cancellationToken);

            if (row is null ||
                row.AccountId == Guid.Empty ||
                row.ProfileId != profile.ProfileId ||
                row.ModuleEpoch is null ||
                row.ModuleEpoch == Guid.Empty ||
                !row.IsAdult ||
                !row.IsOptedIn ||
                !row.IsActive ||
                row.IsRestricted ||
                !row.IsOwnerActive)
            {
                return null;
            }

            return new AiAuthorizedActor(row.AccountId, row.ProfileId, AiModule.Social);
        }

        private sealed record ActorEligibilityRow(
            Guid AccountId,
            Guid ProfileId,
            Guid? ModuleEpoch,
            bool IsAdult,
            bool IsOptedIn,
            bool IsActive,
            bool IsRestricted,
            bool IsOwnerActive);
    }

    private sealed class SocialContextualAiPrivacyNoticeGate(
        IAiPrivacyAcknowledgementRepository? acknowledgements = null)
        : IAiPrivacyNoticeGate
    {
        public async Task<AiPrivacyNoticeGateOutcome> EvaluateAsync(
            AiAuthorizedActor actor,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (actor is null || actor.Module != AiModule.Social || actor.UserId == Guid.Empty || actor.ModuleProfileId == Guid.Empty)
                return AiPrivacyNoticeGateOutcome.Denied;

            if (acknowledgements is null)
                return AiPrivacyNoticeGateOutcome.PolicyNotVerified;

            var state = await acknowledgements.ReadAsync(actor, cancellationToken);
            if (state.Outcome != AiAcknowledgementOutcome.Available ||
                state.State is not { Acknowledged: true })
            {
                return AiPrivacyNoticeGateOutcome.NoticeRequired;
            }

            return AiPrivacyNoticeGateOutcome.Satisfied;
        }
    }

    private sealed class FailClosedSocialContextualRecommendationGenerator(
        IAiProviderDispatchBoundary dispatchBoundary)
        : IAiContextualRecommendationGenerator
    {
        public Task<string> GenerateRecommendationAsync(
            AiModule module,
            AiAuthorizedActor actor,
            AiConsentPurpose purpose,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Admitted pending consent reference is required.");
        }

        public async Task<string> GenerateRecommendationAsync(
            AiModule module,
            AiAuthorizedActor actor,
            AiConsentPendingReference pendingConsent,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(actor);
            ArgumentNullException.ThrowIfNull(pendingConsent);
            cancellationToken.ThrowIfCancellationRequested();

            if (module != AiModule.Social)
                throw new UnauthorizedAccessException("Social contextual AI generator only serves the social module.");

            var binding = new AiProviderDispatchBinding(
                actor,
                pendingConsent.Reference.Operation.OperationId,
                new AiAcknowledgementRevision(pendingConsent.ConsentRevision, 1));

            var receipt = await dispatchBoundary.DispatchContextualAsync(
                binding,
                pendingConsent,
                _ => Task.CompletedTask,
                cancellationToken);

            if (receipt.Outcome != AiProviderDispatchOutcome.Sent)
                throw new InvalidOperationException($"Social contextual AI dispatch is unavailable ({receipt.Outcome}).");

            throw new InvalidOperationException("Live provider transport adapter is not configured.");
        }
    }

    private sealed class SocialContextualAiPrivilegeCheck(
        IServiceScopeFactory scopes,
        SocialContextualAiRuntimeOptions runtime) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SocialDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            if (runtime.SelfContext)
            {
                // Check the real login used by request transactions, not a temporary
                // SET ROLE inside startup. Never accept a privileged owner connection.
                var selfReady = await db.Database.SqlQuery<bool>($"""
                    SELECT current_user = {runtime.Role} AND session_user = {runtime.Role}
                    AND NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname IN (current_user,session_user)
                        AND (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole))
                    AND NOT EXISTS (
                        SELECT 1 FROM unnest(ARRAY[
                            'andril_social_ai.consents','andril_social_ai.consent_requests',
                            'andril_social_ai.consent_invalidations','andril_social_ai.consent_decision_audit',
                            'andril_social_ai.consent_audit_holds','andril_social_ai.module_epochs',
                            'andril_social_ai.self_context_ownership','andril_social_ai.self_context_interactions'
                        ]) entry(name)
                        LEFT JOIN pg_class r ON r.oid=to_regclass(entry.name)
                        WHERE r.oid IS NULL OR NOT r.relforcerowsecurity OR NOT row_security_active(r.oid)
                            OR pg_has_role(current_user,r.relowner,'MEMBER')
                            OR has_any_column_privilege(r.oid,'SELECT,INSERT,UPDATE,REFERENCES')
                            OR has_table_privilege(r.oid,'DELETE,TRUNCATE'))
                    AND NOT EXISTS (
                        SELECT 1 FROM unnest(ARRAY[
                            'andril_social.social_safety_lock()',
                            'andril_social_ai.read_self_context_actor_epoch(uuid,uuid,uuid,uuid)',
                            'andril_social_ai.read_selected_self_context(uuid,uuid,uuid,uuid,uuid)',
                            'andril_social_ai.read_interrupted_self_context(uuid,uuid,uuid,uuid,uuid)',
                            'andril_social_ai.is_current_module_epoch(uuid,uuid,uuid)',
                            'andril_social_ai.create_self_context(uuid,uuid,uuid,uuid,uuid,uuid)',
                            'andril_social_ai.read_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid)',
                            'andril_social_ai.record_self_interaction(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid,integer,text,uuid)',
                            'andril_social_ai.read_self_interaction(uuid,uuid)',
                            'andril_social_ai.continue_self_context(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid)',
                            'andril_social_ai.operate_self_consent(uuid,uuid,uuid,uuid,uuid,uuid,text,uuid,uuid,uuid)'
                        ]) f(signature)
                        WHERE NOT coalesce(has_function_privilege(to_regprocedure(f.signature),'EXECUTE'),false))
                    AND coalesce(has_function_privilege(
                        to_regprocedure('andril_social_ai.operate_self_attempt_metadata(uuid,uuid,uuid,uuid,uuid,uuid,text,uuid,uuid)'),
                        'EXECUTE'),false) = {runtime.MockProvider}
                    AND coalesce(has_function_privilege(
                        to_regprocedure('andril_social_ai.complete_self_mock_result(uuid,uuid,uuid,uuid,uuid,uuid,uuid,uuid,bytea)'),
                        'EXECUTE'),false) = {runtime.MockProvider}
                    AS "Value"
                    """).SingleAsync(cancellationToken);
                await tx.RollbackAsync(cancellationToken);
                if (!selfReady) throw new InvalidOperationException("Social self-context runtime privileges are invalid.");
                return;
            }
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('role', {runtime.Role}, true)", cancellationToken);
            var ready = await db.Database.SqlQuery<bool>($"""
                SELECT coalesce(has_function_privilege(
                    to_regprocedure('andril_social_ai.read_social_contextual_actor_state(uuid)'), 'EXECUTE'), false)
                AND coalesce(has_function_privilege(
                    to_regprocedure('andril_social_ai.is_current_module_epoch(uuid,uuid,uuid)'), 'EXECUTE'), false)
                AND NOT EXISTS (
                    SELECT 1 FROM unnest(ARRAY[
                        'andril_social_ai.consents',
                        'andril_social_ai.consent_requests',
                        'andril_social_ai.consent_invalidations',
                        'andril_social_ai.consent_decision_audit',
                        'andril_social_ai.consent_audit_holds',
                        'andril_social_ai.module_epochs'
                    ]) AS entry(name)
                    LEFT JOIN pg_class r ON r.oid = to_regclass(entry.name)
                    WHERE r.oid IS NULL
                        OR NOT row_security_active(r.oid)
                        OR pg_has_role(current_user, r.relowner, 'MEMBER')
                        OR has_any_column_privilege(r.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
                        OR has_table_privilege(r.oid, 'DELETE,TRUNCATE')) AS "Value"
                """).SingleAsync(cancellationToken);
            await tx.RollbackAsync(cancellationToken);
            if (!ready)
                throw new InvalidOperationException("Social contextual AI database privileges are invalid.");
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
