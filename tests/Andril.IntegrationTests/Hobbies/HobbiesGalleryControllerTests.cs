using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Andril.API.Controllers.Hobbies;
using Andril.Hobbies.DTOs;
using Andril.Hobbies.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Andril.IntegrationTests.Hobbies;

public sealed class HobbiesGalleryControllerTests
{
    private readonly FakeGalleryService _fakeService = new();

    private HobbiesGalleryController CreateController()
    {
        var controller = new HobbiesGalleryController(_fakeService);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        return controller;
    }

    [Fact]
    public void Controller_HasNonControllerAttribute()
    {
        var isNonController = typeof(HobbiesGalleryController).IsDefined(typeof(NonControllerAttribute), inherit: false);
        Assert.True(isNonController, "HobbiesGalleryController must be marked [NonController] to prevent premature runtime activation.");
    }

    [Fact]
    public void Constructor_WithNullService_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new HobbiesGalleryController(null!));
    }

    [Fact]
    public async Task GetMineAsync_ReturnsOkWithPhotos()
    {
        var controller = CreateController();
        var result = await controller.GetMineAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(ok.Value);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task GetMineByIdAsync_WhenFound_ReturnsOk()
    {
        var id = Guid.NewGuid();
        _fakeService.ExistingPhotoId = id;

        var controller = CreateController();
        var result = await controller.GetMineByIdAsync(id, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(ok.Value);
    }

    [Fact]
    public async Task GetMineByIdAsync_WhenNotFound_ReturnsNotFound()
    {
        var controller = CreateController();
        var result = await controller.GetMineByIdAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task UpdateTitleAsync_WhenSuccess_ReturnsNoContent()
    {
        var id = Guid.NewGuid();
        _fakeService.ExistingPhotoId = id;

        var controller = CreateController();
        var result = await controller.UpdateTitleAsync(id, new UpdatePhotoTitleRequest("New Title"), CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
    }

    [Fact]
    public async Task UpdateTitleAsync_WhenNotFound_ReturnsNotFound()
    {
        var controller = CreateController();
        var result = await controller.UpdateTitleAsync(Guid.NewGuid(), new UpdatePhotoTitleRequest("Title"), CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task SelectCoverAsync_WhenSuccess_ReturnsNoContent()
    {
        var id = Guid.NewGuid();
        _fakeService.ExistingPhotoId = id;

        var controller = CreateController();
        var result = await controller.SelectCoverAsync(id, CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
    }

    [Fact]
    public async Task SelectCoverAsync_WhenNotFound_ReturnsNotFound()
    {
        var controller = CreateController();
        var result = await controller.SelectCoverAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.IsType<NotFoundResult>(result);
    }

    private sealed class FakeGalleryService : IGalleryService
    {
        public Guid? ExistingPhotoId { get; set; }

        public Task<IReadOnlyList<GalleryPhotoDto>> GetMineAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<GalleryPhotoDto> list = Array.Empty<GalleryPhotoDto>();
            return Task.FromResult(list);
        }

        public Task<GalleryPhotoDto?> GetMineByIdAsync(Guid mediaId, CancellationToken cancellationToken = default)
        {
            if (mediaId == ExistingPhotoId)
            {
                var dto = new GalleryPhotoDto(mediaId, "Test Title", "Test Desc", "Art", "image/jpeg", DateTimeOffset.UtcNow, false, true);
                return Task.FromResult<GalleryPhotoDto?>(dto);
            }
            return Task.FromResult<GalleryPhotoDto?>(null);
        }

        public Task<bool> UpdateTitleAsync(Guid mediaId, string? title, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(mediaId == ExistingPhotoId);
        }

        public Task<bool> SelectCoverAsync(Guid mediaId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(mediaId == ExistingPhotoId);
        }
    }
}
