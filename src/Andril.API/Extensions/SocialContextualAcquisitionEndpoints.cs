using Andril.AI.ChatBox;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.AI.Recommendations;
using Andril.AI.Providers;
using System.Security.Cryptography;
using System.Text;
using Andril.API.Authentication;
using Andril.API.Authorization.Social;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.AI;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Andril.API.Extensions;

/// <summary>Default-off, authenticated, content-free C02 acquisition and explicit decision.
/// The server creates evidence from the authenticated action, never from a supplied evidence ID.
/// Each phase is independently reauthorized; a lost response reconciles the exact request.
/// No provider dispatch, automatic consent or context-content access is exposed.</summary>
internal static class SocialContextualAcquisitionEndpoints
{
    internal static void Map(RouteGroupBuilder group, bool mockProvider = false)
    {
        group.MapPost("/context/acquire", AcquireAsync);
        group.MapGet("/context/recover", RecoverAsync);
        group.MapPost("/context/recover", ReconcileAsync);
        group.MapPost("/consent/decision", DecideAsync);
        if (mockProvider) group.MapPost("/mock/evaluate", EvaluateMockAsync);
    }

    internal sealed record AcquireRequest(Guid RequestId, Guid? PreviousConversationId = null, Guid? PreviousOperationId = null);
    internal sealed record DecisionRequest(Guid RequestId, Guid ConversationId, Guid OperationId,
        Guid OfferRevision, string NoticeRevision, string Action);
    internal sealed record MockRequest(Guid ConversationId, Guid OperationId);

    private static async Task<IResult> EvaluateMockAsync(MockRequest request,HttpContext http,
        ICurrentUser currentUser,IOnboardingIdentity identity,IAiActorAuthorization authorization,
        SocialDbContext db,PostgresSocialContextualConversationOwnership ownership,
        AiContextualConsentService consent,IAiContextualConsentRepository repository,
        MockAiResponseProvider provider,CancellationToken token)
    {
        http.Response.Headers.CacheControl="no-store";
        if (!TrySession(http,currentUser,identity,out var session)) return Results.Unauthorized();
        if (request is null || request.ConversationId==Guid.Empty || request.OperationId==Guid.Empty)
            return Results.BadRequest(new {error="invalid_mock_request"});
        try
        {
            var actor=await authorization.GetAuthorizedActorAsync(AiModule.Social,token);
            if (actor is null) return Results.Forbid();
            AiConsentReference? reference;
            await using (var tx=await db.Database.BeginTransactionAsync(token))
            {
                reference=await ownership.ResolveReferenceAsync(db,actor,session,
                    request.ConversationId,request.OperationId,token);
                await tx.RollbackAsync(token);
            }
            if (reference is null) return Results.Forbid();
            var status=await consent.ReadStatusAsync(reference,token);
            if (status.Outcome!=AiConsentOutcome.Status ||
                status.Snapshot is not {State:AiConsentState.GrantedUnused} grant)
                return Results.Conflict(new {error="mock_consent_unavailable"});
            if (repository is not PostgresSocialContextualConsentRepository canonical)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var pending=await canonical.IssueServerAttemptMetadataAsync(reference,grant.Revision,token);
            if (pending is null) return Results.Conflict(new {error="mock_attempt_unavailable"});
            // The isolated M1 mock receives a fixed synthetic prompt. No Social
            // message, profile, participant data or client prompt reaches it.
            var response=await provider.GenerateAsync(new AiProviderPrompt(AiModule.Social,
                "Synthetic Social self-context mock recommendation"),token);
            if (!response.IsMock || string.IsNullOrWhiteSpace(response.Text))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var digest=SHA256.HashData(Encoding.UTF8.GetBytes(response.Text));
            if (!await canonical.CompleteServerMockResultAsync(pending,digest,token))
                return Results.Conflict(new {error="mock_result_suppressed"});
            return Results.Ok(new {kind="mock",content=response.Text});
        }
        catch(Exception ex) when(ex is UnauthorizedAccessException or ProfileAccessDeniedException)
        { return Results.Forbid(); }
        catch(InvalidOperationException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    private static bool TrySession(HttpContext http, ICurrentUser user, IOnboardingIdentity identity,
        out Guid session)
    {
        session = Guid.Empty;
        return VerifiedUserSubject.GetId(http.User) is { } verified && http.User.FindAll("exp").Count() == 1 &&
            AccountSessionRuntimeExtensions.TryReadSessionClaims(http,user,identity,TimeProvider.System,
                out var subject,out session,out _) && verified == subject;
    }

    // Recovery never creates an offer, records a decision or refreshes a grant.
    // Consent status can expire an unused grant at the original five-minute deadline.
    private static async Task<IResult> RecoverAsync(HttpContext http, ICurrentUser currentUser,
        IOnboardingIdentity identity, IAiActorAuthorization authorization, SocialDbContext db,
        PostgresSocialContextualConversationOwnership ownership, AiContextualConsentService consent,
        CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!TrySession(http,currentUser,identity,out var session)) return Results.Unauthorized();
        try
        {
            var actor = await authorization.GetAuthorizedActorAsync(AiModule.Social,token);
            if (actor is null) return Results.Forbid();
            AiConsentReference? reference;
            await using (var tx=await db.Database.BeginTransactionAsync(token))
            {
                reference=await ownership.ReadSelectedAsync(db,actor,session,token);
                await tx.RollbackAsync(token);
            }
            if (reference is null) return Results.NotFound(new {error="no_selected_context"});
            var result=await consent.ReadStatusAsync(reference,token);
            var snapshot=result.Snapshot;
            var state=result.Outcome switch
            {
                AiConsentOutcome.Expired=>"Expired",
                AiConsentOutcome.Revoked=>"Revoked",
                AiConsentOutcome.Status when snapshot?.State is AiConsentState.AwaitingConsent
                    or AiConsentState.GrantedUnused or AiConsentState.Declined => snapshot.State.ToString(),
                _=>null
            };
            if (state is null) return Results.Conflict(new {error="context_not_available"});
            var notice = state=="AwaitingConsent"?snapshot!.Notice:null;
            return Results.Ok(new
            {
                outcome=result.Outcome.ToString(),state,revision=snapshot?.Revision,
                conversationId=reference.Operation.ConversationId,operationId=reference.Operation.OperationId,
                sessionEpoch=reference.SessionEpoch,moduleEpoch=reference.ModuleEpoch,
                noticeRevision=notice?.Revision,recommendationDescription=notice?.RecommendationDescription,
                currentConversationUseDescription=notice?.CurrentConversationUseDescription
            });
        }
        catch(Exception ex) when(ex is UnauthorizedAccessException or ProfileAccessDeniedException)
        { return Results.Forbid(); }
        catch(InvalidOperationException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    // Explicit user recovery can finish a previously committed request, but never
    // creates an interaction or grants consent. GET remains read-only.
    private static async Task<IResult> ReconcileAsync(HttpContext http, ICurrentUser currentUser,
        IOnboardingIdentity identity, IAiActorAuthorization authorization, SocialDbContext db,
        PostgresSocialContextualConversationOwnership ownership, AiContextualConsentService consent,
        CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!TrySession(http,currentUser,identity,out var session)) return Results.Unauthorized();
        try
        {
            var actor=await authorization.GetAuthorizedActorAsync(AiModule.Social,token);
            if (actor is null) return Results.Forbid();
            (AiConsentReference Reference, Guid RequestId, Guid EvidenceId)? interrupted;
            await using (var tx=await db.Database.BeginTransactionAsync(token))
            {
                interrupted=await ownership.ReadInterruptedAsync(db,actor,session,token);
                await tx.RollbackAsync(token);
            }
            if (interrupted is { } original)
            {
                // Canonical consent transaction independently rechecks current ownership,
                // exact event, session, notice and revision. Concurrent recovery is idempotent.
                await consent.IssueOfferForVerifiedRequestAsync(original.Reference.Operation,
                    original.Reference.Purpose,original.RequestId,original.EvidenceId,token);
            }
            return await RecoverAsync(http,currentUser,identity,authorization,db,ownership,consent,token);
        }
        catch(Exception ex) when(ex is UnauthorizedAccessException or ProfileAccessDeniedException)
        { return Results.Forbid(); }
        catch(InvalidOperationException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    private static async Task<IResult> AcquireAsync(AcquireRequest request, HttpContext http,
        ICurrentUser currentUser,IOnboardingIdentity identity, IAiActorAuthorization authorization,
        SocialDbContext db,PostgresSocialContextualConversationOwnership ownership,
        AiContextualConsentService consent,CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!TrySession(http,currentUser,identity,out var session)) return Results.Unauthorized();
        if (request is null || request.RequestId == Guid.Empty ||
            request.PreviousConversationId.HasValue != request.PreviousOperationId.HasValue ||
            request.PreviousConversationId == Guid.Empty || request.PreviousOperationId == Guid.Empty)
            return Results.BadRequest(new {error="invalid_context_acquisition"});
        try
        {
            var actor=await authorization.GetAuthorizedActorAsync(AiModule.Social,token);
            if (actor is null) return Results.Forbid();
            AiConsentReference reference;
            Guid evidenceId;
            await using (var tx=await db.Database.BeginTransactionAsync(token))
            {
                if (request.PreviousConversationId is Guid conversation && request.PreviousOperationId is Guid operation)
                {
                    var previous=await ownership.ResolveReferenceAsync(db,actor,session,conversation,operation,token);
                    if (previous is null) return Results.Forbid();
                    var continued=await ownership.ContinueAsync(db,previous,request.RequestId,token);
                    if (continued is null) return Results.Conflict(new {error="context_not_available"});
                    (reference,evidenceId)=continued.Value;
                }
                else
                {
                    var created=await ownership.CreateAsync(db,actor,session,request.RequestId,token);
                    if (created is null) return Results.Conflict(new {error="context_not_available"});
                    var evidence=await ownership.RecordInteractionAsync(db,created,request.RequestId,
                        SocialConsentInteractionKind.ExplicitRequest,null,token);
                    if (evidence is not Guid id || id==Guid.Empty) return Results.Forbid();
                    reference=created; evidenceId=id;
                }
                await tx.CommitAsync(token);
            }
            var result=await consent.IssueOfferForVerifiedRequestAsync(reference.Operation,reference.Purpose,
                request.RequestId,evidenceId,token);
            if (result.Outcome is not (AiConsentOutcome.Offered or AiConsentOutcome.AlreadyRecorded) ||
                result.Snapshot is not { State:AiConsentState.AwaitingConsent } snapshot || snapshot.Reference != reference)
                return Results.Conflict(new {error="context_offer_not_available"});
            return Results.Ok(new
            {
                outcome=result.Outcome.ToString(),state=snapshot.State.ToString(),revision=snapshot.Revision,
                conversationId=reference.Operation.ConversationId,operationId=reference.Operation.OperationId,
                sessionEpoch=reference.SessionEpoch,moduleEpoch=reference.ModuleEpoch,
                noticeRevision=snapshot.Notice.Revision,recommendationDescription=snapshot.Notice.RecommendationDescription,
                currentConversationUseDescription=snapshot.Notice.CurrentConversationUseDescription
            });
        }
        catch(Exception ex) when(ex is UnauthorizedAccessException or ProfileAccessDeniedException)
        { return Results.Forbid(); }
        catch(InvalidOperationException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    private static async Task<IResult> DecideAsync(DecisionRequest request,HttpContext http,
        ICurrentUser currentUser,IOnboardingIdentity identity,IAiActorAuthorization authorization,
        SocialDbContext db,PostgresSocialContextualConversationOwnership ownership,
        AiContextualConsentService consent,CancellationToken token)
    {
        http.Response.Headers.CacheControl="no-store";
        if (!TrySession(http,currentUser,identity,out var session)) return Results.Unauthorized();
        if (request is null || request.RequestId==Guid.Empty || request.ConversationId==Guid.Empty ||
            request.OperationId==Guid.Empty || request.OfferRevision==Guid.Empty ||
            !string.Equals(request.NoticeRevision,PostgresSocialConsentTransactionAuthority.DefaultNoticeRevision,StringComparison.Ordinal) ||
            request.Action is not ("allow" or "not_now"))
            return Results.BadRequest(new {error="invalid_context_decision"});
        try
        {
            var actor=await authorization.GetAuthorizedActorAsync(AiModule.Social,token);
            if(actor is null) return Results.Forbid();
            var decision=request.Action=="allow"?AiConsentDecision.Allow:AiConsentDecision.NotNow;
            AiConsentReference reference;
            Guid evidenceId;
            await using(var tx=await db.Database.BeginTransactionAsync(token))
            {
                var resolved=await ownership.ResolveReferenceAsync(db,actor,session,request.ConversationId,request.OperationId,token);
                if(resolved is null) return Results.Forbid();
                var evidence=await ownership.RecordInteractionAsync(db,resolved,request.RequestId,
                    decision==AiConsentDecision.Allow?SocialConsentInteractionKind.Allow:SocialConsentInteractionKind.NotNow,
                    request.OfferRevision,token);
                if(evidence is not Guid id || id==Guid.Empty) return Results.Conflict(new {error="context_decision_not_available"});
                reference=resolved; evidenceId=id;
                await tx.CommitAsync(token);
            }
            var result=await consent.ApplyAsync(new AiConsentDecisionRequest(reference,request.RequestId,
                request.OfferRevision,decision,evidenceId),token);
            return Results.Ok(new {outcome=result.Outcome.ToString(),state=result.Snapshot?.State.ToString(),
                revision=result.Snapshot?.Revision});
        }
        catch(Exception ex) when(ex is UnauthorizedAccessException or ProfileAccessDeniedException)
        { return Results.Forbid(); }
        catch(InvalidOperationException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }
}
