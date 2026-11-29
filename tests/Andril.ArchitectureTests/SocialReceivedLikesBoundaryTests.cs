using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Andril.API.Authorization.Social;
using Andril.API.Controllers.Social;
using Andril.Common.Accounts.Profiles;
using Andril.Shared.Authentication;
using Andril.Social.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Andril.ArchitectureTests;

public sealed class SocialReceivedLikesBoundaryTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void ControllerRequiresAuthenticationAndExplicitFeatureDiscovery()
    {
        var controller = typeof(SocialReceivedLikesController);
        Assert.NotNull(controller.GetCustomAttribute<AuthorizeAttribute>());
        Assert.NotNull(controller.GetCustomAttribute<NonControllerAttribute>());
        Assert.NotNull(controller.GetCustomAttribute<ReceivedLikesPrivateResponseAttribute>());
        Assert.Equal("api/v1/social/relationships", controller.GetCustomAttribute<RouteAttribute>()!.Template);
        Assert.Equal(new[] { typeof(SocialReceivedLikesAccessService) },
            Assert.Single(controller.GetConstructors()).GetParameters().Select(p => p.ParameterType));
    }

    [Fact]
    public void ServiceUsesOwnedIdentityAndExistingRepositoryWithoutEntitlementOrCommunicationDependencies()
    {
        Assert.Equal(new[] { typeof(IPrivateProfileService), typeof(ISocialReceivedLikesRepository), typeof(ICurrentUser) },
            Assert.Single(typeof(SocialReceivedLikesAccessService).GetConstructors()).GetParameters().Select(p => p.ParameterType));
        Assert.Equal(new[] { "AcknowledgeAsync", "ListReceivedLikesAsync", "RecordDisclosablePositiveInterestAsync" },
            typeof(ISocialReceivedLikesRepository).GetMethods().Select(m => m.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AcknowledgementInputRequiresBothExplicitFieldsAndRejectsUnknownIdentityFields()
    {
        Assert.Equal(JsonUnmappedMemberHandling.Disallow,
            typeof(SocialDisclosureAcknowledgementRequest).GetCustomAttribute<JsonUnmappedMemberHandlingAttribute>()!.UnmappedMemberHandling);
        foreach (var property in typeof(SocialDisclosureAcknowledgementRequest).GetProperties())
            Assert.NotNull(property.GetCustomAttribute<JsonRequiredAttribute>());
        foreach (var body in new[] { "{}", "{\"acknowledged\":true}",
            "{\"policyVersion\":\"v\",\"acknowledged\":true,\"profileId\":\"foreign\"}" })
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SocialDisclosureAcknowledgementRequest>(body, Json));
    }

    [Fact]
    public void ReceivedPageContainsOnlySafeCardFieldsAndPagination()
    {
        var card = new SocialReceivedLike(Guid.NewGuid(), "Public display name", DateTime.UtcNow);
        using var page = JsonDocument.Parse(JsonSerializer.Serialize(new SocialReceivedLikesResponse([card], null), Json));
        Assert.Equal(new[] { "items", "nextCursor" }, page.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "displayName", "likedAtUtc", "profileId" },
            Assert.Single(page.RootElement.GetProperty("items").EnumerateArray()).EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void InternalAcknowledgementEvidenceCannotSerializeOrPrintPrivateIdentifiers()
    {
        var evidence = new SocialInterestDisclosureAcknowledgement(Guid.NewGuid(), SocialReceivedLikesPolicy.Version, DateTime.UtcNow, Guid.NewGuid());
        Assert.Equal("{}", JsonSerializer.Serialize(evidence, Json));
        Assert.DoesNotContain(evidence.Id.ToString(), evidence.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(evidence.Revision.ToString(), evidence.ToString(), StringComparison.OrdinalIgnoreCase);
        var response = new SocialDisclosureAcknowledgementResponse(evidence.Id, evidence.PolicyVersion, evidence.AcknowledgedAtUtc, SocialReceivedLikesPolicy.SenderNotice);
        using var publicEvidence = JsonDocument.Parse(JsonSerializer.Serialize(response, Json));
        Assert.Equal(new[] { "acknowledgedAtUtc", "acknowledgementId", "notice", "policyVersion" },
            publicEvidence.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void LegacyInterestPayloadRetainsItsOriginalShapeWithoutInferredDisclosure()
    {
        var target = Guid.NewGuid();
        using var legacy = JsonDocument.Parse(JsonSerializer.Serialize(new SocialRecordInterestRequest(target, true), Json));
        Assert.Equal(new[] { "isPositive", "targetProfileId" }, legacy.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var request = JsonSerializer.Deserialize<SocialRecordInterestRequest>(legacy.RootElement.GetRawText(), Json)!;
        Assert.Null(request.DisclosureAcknowledgementId);
        Assert.Null(request.DisclosurePolicyVersion);
    }
}
