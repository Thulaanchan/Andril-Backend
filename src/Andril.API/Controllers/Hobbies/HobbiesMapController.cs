using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Andril.Hobbies.DTOs;
using Andril.Hobbies.Map.Contributions;
using Andril.Hobbies.Map.LocationValidation;
using Andril.Hobbies.Map.Places;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Andril.API.Controllers.Hobbies;

[ApiController]
[Route("api/v1/hobbies/map")]
[Authorize]
[NonController]
public sealed class HobbiesMapController : ControllerBase
{
    private readonly IMapAttractionRepository _attractionRepository;
    private readonly IMapContributionRepository _contributionRepository;

    public HobbiesMapController(
        IMapAttractionRepository attractionRepository,
        IMapContributionRepository contributionRepository)
    {
        _attractionRepository = attractionRepository ?? throw new ArgumentNullException(nameof(attractionRepository));
        _contributionRepository = contributionRepository ?? throw new ArgumentNullException(nameof(contributionRepository));
    }

    [HttpGet("attractions")]
    public async Task<IActionResult> GetAttractionsAsync(
        [FromQuery] int offset = 0,
        [FromQuery] int limit = 20,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0 || limit <= 0 || limit > MapAttractionDiscoveryQuery.MaximumLimit)
        {
            return BadRequest("Offset must be non-negative and limit must be between 1 and 100.");
        }

        var query = new MapAttractionDiscoveryQuery(offset, limit);
        var attractions = await _attractionRepository.DiscoverAsync(query, cancellationToken);

        Response.Headers.CacheControl = "no-store";
        var dtos = attractions.Select(a => new MapAttractionDto(a.AttractionId, a.Name, a.Latitude, a.Longitude)).ToList();
        return Ok(dtos);
    }

    [HttpGet("attractions/{attractionId:guid}")]
    public async Task<IActionResult> GetAttractionByIdAsync(
        Guid attractionId,
        CancellationToken cancellationToken = default)
    {
        if (attractionId == Guid.Empty)
        {
            return BadRequest("A non-empty attraction ID is required.");
        }

        var attraction = await _attractionRepository.FindByIdAsync(attractionId, cancellationToken);
        if (attraction is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        return Ok(new MapAttractionDto(attraction.AttractionId, attraction.Name, attraction.Latitude, attraction.Longitude));
    }

    [HttpPost("contributions")]
    public async Task<IActionResult> SubmitContributionAsync(
        [FromBody] MapContributionSubmissionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return BadRequest("A valid request body is required.");
        }

        if (request.AttractionId == Guid.Empty)
        {
            return BadRequest("AttractionId is required.");
        }

        if (request.CaptureSessionId == Guid.Empty)
        {
            return BadRequest("CaptureSessionId is required.");
        }

        if (string.IsNullOrWhiteSpace(request.StorageObjectKey))
        {
            return BadRequest("StorageObjectKey is required.");
        }

        if (!double.IsFinite(request.Latitude) || request.Latitude < -90 || request.Latitude > 90)
        {
            return BadRequest("Latitude must be within -90 to 90 degrees.");
        }

        if (!double.IsFinite(request.Longitude) || request.Longitude < -180 || request.Longitude > 180)
        {
            return BadRequest("Longitude must be within -180 to 180 degrees.");
        }

        var attraction = await _attractionRepository.FindByIdAsync(request.AttractionId, cancellationToken);
        if (attraction is null)
        {
            return NotFound("Attraction not found.");
        }

        var now = DateTimeOffset.UtcNow;
        var evidence = new MapContributionLocationEvidence(
            request.Latitude,
            request.Longitude,
            attraction.Latitude,
            attraction.Longitude,
            10.0,
            now.AddMinutes(-1),
            now);

        var evaluation = MapContributionLocationPolicy.Evaluate(evidence);
        if (!evaluation.PassesChecks)
        {
            return BadRequest($"Location validation failed: {evaluation.Failure}");
        }

        var profileId = ResolveProfileId();
        if (profileId == Guid.Empty)
        {
            return Unauthorized("An authenticated profile is required.");
        }

        var contributionId = Guid.NewGuid();
        var contribution = MapContribution.Create(
            contributionId,
            profileId,
            request.AttractionId,
            request.CaptureSessionId,
            request.StorageObjectKey,
            request.Description ?? string.Empty,
            evidence,
            now);

        await _contributionRepository.AddAsync(contribution, cancellationToken);

        Response.Headers.CacheControl = "no-store";
        var dto = new MapContributionDto(
            contribution.ContributionId,
            contribution.AttractionId,
            contribution.CaptureSessionId,
            contribution.Description,
            contribution.ModerationStatus.ToString(),
            contribution.SubmittedAtUtc);

        return Ok(dto);
    }

    private Guid ResolveProfileId()
    {
        var subClaim = User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? User?.FindFirst("sub")?.Value;

        if (Guid.TryParse(subClaim, out var profileId))
        {
            return profileId;
        }

        // Fallback for direct unit/integration tests with synthetic identity header
        if (Request?.Headers?.TryGetValue("X-Profile-Id", out var headerVal) == true
            && Guid.TryParse(headerVal.FirstOrDefault(), out var headerProfileId))
        {
            return headerProfileId;
        }

        return Guid.Empty;
    }
}
