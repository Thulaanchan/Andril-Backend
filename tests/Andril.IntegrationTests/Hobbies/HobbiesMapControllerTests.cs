using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Andril.API.Controllers.Hobbies;
using Andril.Hobbies.DTOs;
using Andril.Hobbies.Map.Contributions;
using Andril.Hobbies.Map.Places;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Andril.IntegrationTests.Hobbies;

public sealed class HobbiesMapControllerTests
{
    private readonly FakeAttractionRepository _attractionRepo = new();
    private readonly FakeContributionRepository _contributionRepo = new();

    private HobbiesMapController CreateController(Guid? profileId = null)
    {
        var controller = new HobbiesMapController(_attractionRepo, _contributionRepo);
        var httpContext = new DefaultHttpContext();
        if (profileId.HasValue)
        {
            var claims = new[] { new Claim(ClaimTypes.NameIdentifier, profileId.Value.ToString()) };
            var identity = new ClaimsIdentity(claims, "TestAuth");
            httpContext.User = new ClaimsPrincipal(identity);
        }
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext
        };
        return controller;
    }

    [Fact]
    public void Controller_HasNonControllerAttribute()
    {
        var isNonController = typeof(HobbiesMapController).IsDefined(typeof(NonControllerAttribute), inherit: false);
        Assert.True(isNonController, "HobbiesMapController must be marked [NonController] to prevent premature runtime activation.");
    }

    [Fact]
    public void Constructor_WithNullArguments_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new HobbiesMapController(null!, _contributionRepo));
        Assert.Throws<ArgumentNullException>(() => new HobbiesMapController(_attractionRepo, null!));
    }

    [Fact]
    public async Task GetAttractionsAsync_WithValidPagination_ReturnsOk()
    {
        var attraction = MapAttraction.Create(Guid.NewGuid(), "Sigiriya", 7.957, 80.760);
        _attractionRepo.Items.Add(new MapAttractionDiscoveryItem(attraction.AttractionId, attraction.Name, attraction.Latitude, attraction.Longitude));

        var controller = CreateController();
        var result = await controller.GetAttractionsAsync(0, 10, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var list = Assert.IsAssignableFrom<IReadOnlyList<MapAttractionDto>>(ok.Value);
        Assert.Single(list);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData(-1, 10)]
    [InlineData(0, 0)]
    [InlineData(0, 101)]
    public async Task GetAttractionsAsync_WithInvalidPagination_ReturnsBadRequest(int offset, int limit)
    {
        var controller = CreateController();
        var result = await controller.GetAttractionsAsync(offset, limit, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task GetAttractionByIdAsync_WhenFound_ReturnsOk()
    {
        var attractionId = Guid.NewGuid();
        var attraction = MapAttraction.Create(attractionId, "Temple of the Tooth", 7.2936, 80.6413);
        _attractionRepo.Attractions[attractionId] = attraction;

        var controller = CreateController();
        var result = await controller.GetAttractionByIdAsync(attractionId, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<MapAttractionDto>(ok.Value);
        Assert.Equal("Temple of the Tooth", dto.Name);
    }

    [Fact]
    public async Task GetAttractionByIdAsync_WhenNotFound_ReturnsNotFound()
    {
        var controller = CreateController();
        var result = await controller.GetAttractionByIdAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task SubmitContributionAsync_WhenValid_ReturnsOk()
    {
        var attractionId = Guid.NewGuid();
        var attraction = MapAttraction.Create(attractionId, "Nine Arch Bridge", 6.8768, 81.0608);
        _attractionRepo.Attractions[attractionId] = attraction;

        var profileId = Guid.NewGuid();
        var controller = CreateController(profileId);

        var request = new MapContributionSubmissionRequest(
            attractionId,
            Guid.NewGuid(),
            "photos/bridge.jpg",
            "Beautiful morning view",
            6.8768,
            81.0608);

        var result = await controller.SubmitContributionAsync(request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<MapContributionDto>(ok.Value);
        Assert.Equal(attractionId, dto.AttractionId);
        Assert.Equal("PendingReview", dto.Status);
    }

    [Fact]
    public async Task SubmitContributionAsync_WhenLocationMismatch_ReturnsBadRequest()
    {
        var attractionId = Guid.NewGuid();
        var attraction = MapAttraction.Create(attractionId, "Nine Arch Bridge", 6.8768, 81.0608);
        _attractionRepo.Attractions[attractionId] = attraction;

        var profileId = Guid.NewGuid();
        var controller = CreateController(profileId);

        // Coordinates far away (e.g. 10.0, 50.0) -> fails distance check
        var request = new MapContributionSubmissionRequest(
            attractionId,
            Guid.NewGuid(),
            "photos/bridge.jpg",
            "Far away photo",
            10.0,
            50.0);

        var result = await controller.SubmitContributionAsync(request, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    private sealed class FakeAttractionRepository : IMapAttractionRepository
    {
        public Dictionary<Guid, MapAttraction> Attractions { get; } = new();
        public List<MapAttractionDiscoveryItem> Items { get; } = new();

        public Task AddAsync(MapAttraction attraction, CancellationToken cancellationToken = default)
        {
            Attractions[attraction.AttractionId] = attraction;
            return Task.CompletedTask;
        }

        public Task<MapAttraction?> FindByIdAsync(Guid attractionId, CancellationToken cancellationToken = default)
        {
            Attractions.TryGetValue(attractionId, out var attraction);
            return Task.FromResult(attraction);
        }

        public Task<IReadOnlyList<MapAttractionDiscoveryItem>> DiscoverAsync(MapAttractionDiscoveryQuery query, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MapAttractionDiscoveryItem> list = Items;
            return Task.FromResult(list);
        }
    }

    private sealed class FakeContributionRepository : IMapContributionRepository
    {
        public List<MapContribution> Contributions { get; } = new();

        public Task AddAsync(MapContribution contribution, CancellationToken cancellationToken = default)
        {
            Contributions.Add(contribution);
            return Task.CompletedTask;
        }

        public Task<MapContribution?> FindOwnedAsync(Guid contributionId, Guid ownerHobbiesModuleProfileId, CancellationToken cancellationToken = default)
        {
            var match = Contributions.Find(c => c.ContributionId == contributionId && c.OwnerHobbiesModuleProfileId == ownerHobbiesModuleProfileId);
            return Task.FromResult(match);
        }
    }
}
