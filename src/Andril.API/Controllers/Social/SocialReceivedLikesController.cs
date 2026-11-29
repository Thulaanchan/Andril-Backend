using System.Text.Json.Serialization;
using Andril.API.Authorization.Social;
using Andril.Social.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Andril.API.Controllers.Social;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SocialDisclosureAcknowledgementRequest(
    [property: JsonRequired] string PolicyVersion,
    [property: JsonRequired] bool Acknowledged);

public sealed record SocialDisclosureAcknowledgementResponse(Guid AcknowledgementId, string PolicyVersion,
    DateTime AcknowledgedAtUtc, string Notice);
public sealed record SocialReceivedLike(Guid ProfileId, string DisplayName, DateTime LikedAtUtc);
public sealed record SocialReceivedLikesResponse(IReadOnlyList<SocialReceivedLike> Items, string? NextCursor);

/// <summary>Approved newly authorized incoming positives only. Controlled activation
/// is separate; NonController keeps unfinished composition out of default routing.</summary>
[ApiController, Authorize, NonController, SocialMatchingErrors, ReceivedLikesPrivateResponse]
[Route("api/v1/social/relationships")]
[ProducesResponseType<ProblemDetails>(403)]
[ProducesResponseType<ProblemDetails>(503)]
public sealed class SocialReceivedLikesController(SocialReceivedLikesAccessService service) : ControllerBase
{
    [HttpGet("received-likes")]
    [ProducesResponseType<SocialReceivedLikesResponse>(200)]
    [ProducesResponseType<ProblemDetails>(400)]
    [ProducesResponseType(401)]
    public async Task<ActionResult<SocialReceivedLikesResponse>> List([FromQuery] int? limit,
        [FromQuery] string? cursor, CancellationToken token)
    {
        if (Request.Query.TryGetValue("limit", out var limits) && (limits.Count != 1 || limit is null)
            || Request.Query.TryGetValue("cursor", out var cursors) && (cursors.Count != 1 || cursor is null))
            throw new ArgumentException("Invalid Received Likes page.");
        var page = await service.ListAsync(limit ?? ISocialRelationshipListRepository.DefaultPageSize, cursor, token);
        return Ok(new SocialReceivedLikesResponse(page.Items.Select(row =>
            new SocialReceivedLike(row.PeerProfileId, row.DisplayName, row.RecordedAtUtc)).ToArray(), page.NextCursor));
    }

    /// <summary>Explicitly acknowledge that new positive likes can be visible to their
    /// recipients. This operation alone never makes an existing like disclosable.</summary>
    [HttpPost("disclosure-acknowledgements"), StrictSocialJson]
    [ProducesResponseType<SocialDisclosureAcknowledgementResponse>(200)]
    [ProducesResponseType<ProblemDetails>(400)]
    [ProducesResponseType(401)]
    public async Task<ActionResult<SocialDisclosureAcknowledgementResponse>> Acknowledge(
        [FromBody] SocialDisclosureAcknowledgementRequest request, CancellationToken token)
    {
        var result = await service.AcknowledgeAsync(request.PolicyVersion, request.Acknowledged, token);
        return Ok(new SocialDisclosureAcknowledgementResponse(result.Id, result.PolicyVersion,
            result.AcknowledgedAtUtc, SocialReceivedLikesPolicy.SenderNotice));
    }
}

[AttributeUsage(AttributeTargets.Class)]
public sealed class ReceivedLikesPrivateResponseAttribute : Attribute, IResourceFilter, IOrderedFilter
{
    public int Order => int.MinValue;
    public void OnResourceExecuting(ResourceExecutingContext context) => context.HttpContext.Response.OnStarting(() =>
    {
        context.HttpContext.Response.Headers.CacheControl = "private, no-store";
        return Task.CompletedTask;
    });
    public void OnResourceExecuted(ResourceExecutedContext context) { }
}
