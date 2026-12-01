using Andril.API.Authorization.Admin;
using Xunit;

namespace Andril.SecurityTests.Authorization.Admin;

public sealed class AdminGrantFoundationSecurityTests
{
    [Theory]
    [InlineData("moderation.case.read", "learning")]
    [InlineData("moderation.case.read", "hobbies")]
    [InlineData("moderation.case.read", "social")]
    [InlineData("admin.grant.issue", null)]
    public void ValidGrantUsesExactCanonicalScope(string permission, string? scope)
    {
        var req = new AdminGrantChangeRequest(Guid.NewGuid(), Guid.NewGuid(), permission,
            scope, AdminGrantChangeKind.Grant, DateTimeOffset.UtcNow.AddDays(1));
        Assert.True(req.IsValid(DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("moderation.case.read", "Learning")]
    [InlineData("moderation.case.read", "dating")]
    [InlineData("moderation.*", "hobbies")]
    [InlineData("moderation.case.read", "*")]
    [InlineData("moderation.case.read ", "hobbies")]
    public void InvalidScopeOrWildcardIsDenied(string permission, string scope)
    {
        var req = new AdminGrantChangeRequest(Guid.NewGuid(), Guid.NewGuid(), permission,
            scope, AdminGrantChangeKind.Grant, DateTimeOffset.UtcNow.AddDays(1));
        Assert.False(req.IsValid(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task MfaMissingDefaultsToDeny()
    {
        IAdminCurrentMfaEvidenceReader reader = new DenyAllAdminCurrentMfaEvidenceReader();
        Assert.False(await reader.HasCurrentMfaAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task MutationAuthorityDefaultsToDeny()
    {
        IAdminGrantMutationAuthority authority = new DenyAllAdminGrantMutationAuthority();
        Assert.False(await authority.CanMutateAsync(Guid.NewGuid(), "admin.grant.issue", "hobbies"));
    }

    [Fact]
    public void ExpiredOrUnboundedGrantIsDenied()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.False(new AdminGrantChangeRequest(Guid.NewGuid(), Guid.NewGuid(),
            "moderation.case.read", "hobbies", AdminGrantChangeKind.Grant, now).IsValid(now));
        Assert.False(new AdminGrantChangeRequest(Guid.NewGuid(), Guid.NewGuid(),
            "moderation.case.read", "hobbies", AdminGrantChangeKind.Grant,
            DateTimeOffset.MaxValue).IsValid(now));
        Assert.False(new AdminGrantChangeRequest(Guid.NewGuid(), Guid.NewGuid(),
            "moderation.case.read", "hobbies", AdminGrantChangeKind.Grant, null).IsValid(now));
    }
}
