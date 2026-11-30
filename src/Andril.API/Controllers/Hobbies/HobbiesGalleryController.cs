using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Andril.Hobbies.DTOs;
using Andril.Hobbies.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Andril.API.Controllers.Hobbies;

[ApiController]
[Route("api/v1/hobbies/gallery")]
[Authorize]
[NonController]
public sealed class HobbiesGalleryController : ControllerBase
{
    private readonly IGalleryService _galleryService;

    public HobbiesGalleryController(IGalleryService galleryService)
    {
        _galleryService = galleryService ?? throw new ArgumentNullException(nameof(galleryService));
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<GalleryPhotoDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetMineAsync(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var photos = await _galleryService.GetMineAsync(cancellationToken);
        return Ok(photos);
    }

    [HttpGet("{mediaId:guid}")]
    [ProducesResponseType(typeof(GalleryPhotoDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetMineByIdAsync([FromRoute] Guid mediaId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var photo = await _galleryService.GetMineByIdAsync(mediaId, cancellationToken);
        if (photo is null)
        {
            return NotFound();
        }
        return Ok(photo);
    }

    [HttpPut("{mediaId:guid}/title")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateTitleAsync(
        [FromRoute] Guid mediaId,
        [FromBody] UpdatePhotoTitleRequest request,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (request is null)
        {
            return BadRequest();
        }

        var updated = await _galleryService.UpdateTitleAsync(mediaId, request.Title, cancellationToken);
        if (!updated)
        {
            return NotFound();
        }
        return NoContent();
    }

    [HttpPost("{mediaId:guid}/cover")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> SelectCoverAsync(
        [FromRoute] Guid mediaId,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var selected = await _galleryService.SelectCoverAsync(mediaId, cancellationToken);
        if (!selected)
        {
            return NotFound();
        }
        return NoContent();
    }
}

public sealed record UpdatePhotoTitleRequest(string? Title);
