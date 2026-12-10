using System.Security.Claims;
using Andril.API.Authorization.Admin;
using Microsoft.AspNetCore.Authorization;
using Xunit;

namespace Andril.SecurityTests.Authorization.Admin;

public sealed class AdminPermissionLookupFreshnessTests
{
    [Theory]
    [InlineData(false, "unchanged")]
    [InlineData(true, "unchanged")]
    [InlineData(false, "subject-changed")]
    [InlineData(true, "subject-changed")]
    [InlineData(false, "anonymous")]
    [InlineData(true, "anonymous")]
    public async Task PositiveGrantIsBoundToTheStillVerifiedCaller(bool moduleScoped, string change)
    {
        var subject = new Claim("sub", "11111111-1111-4111-8111-111111111111");
        var identity = new ClaimsIdentity(new[] { subject, new Claim("role", "authenticated"),
            new Claim("is_anonymous", "false") }, "TestAuth");
        var reader = new PendingReader();
        IAuthorizationRequirement requirement = moduleScoped
            ? new AdminModulePermissionRequirement("Moderation.Read", "hobbies")
            : new AdminPermissionRequirement("Moderation.Read");
        IAuthorizationHandler handler = moduleScoped
            ? new AdminModulePermissionHandler(reader)
            : new AdminPermissionHandler(reader);
        var context = new AuthorizationHandlerContext(new[] { requirement }, new ClaimsPrincipal(identity), null);

        var pending = handler.HandleAsync(context);
        Assert.False(pending.IsCompleted);
        Assert.Equal(subject.Value, reader.Subject);
        if (change == "subject-changed")
        {
            identity.RemoveClaim(identity.FindFirst("sub")!);
            identity.AddClaim(new Claim("sub", "22222222-2222-4222-8222-222222222222"));
        }
        else if (change == "anonymous")
        {
            identity.RemoveClaim(identity.FindFirst("is_anonymous")!);
            identity.AddClaim(new Claim("is_anonymous", "true"));
        }
        reader.Result.SetResult(true);
        await pending;

        Assert.Equal(change == "unchanged", context.HasSucceeded);
        Assert.Equal(change != "unchanged", context.HasFailed);
    }

    private sealed class PendingReader : IAdminPermissionReader
    {
        public string? Subject { get; private set; }
        public TaskCompletionSource<bool> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> HasPermissionAsync(string verifiedSubject, string permission, string? moduleScope,
            CancellationToken cancellationToken = default)
        {
            Subject = verifiedSubject;
            return Result.Task;
        }
    }
}
