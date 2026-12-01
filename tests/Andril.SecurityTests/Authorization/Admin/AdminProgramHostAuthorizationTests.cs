using System.Security.Claims;
using Andril.API.Authorization.Admin;
using Andril.Common.Moderation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Authorization.Admin;

public sealed class AdminProgramHostAuthorizationTests
{
    [Theory]
    [InlineData(AdminModuleScope.Learning)]
    [InlineData(AdminModuleScope.Hobbies)]
    [InlineData(AdminModuleScope.Social)]
    public async Task ProgramHost_AdminRoleWithMatchingCaseScopeCannotSupplyReviewerGrant(string module)
    {
        using var factory = new WebApplicationFactory<Program>();
        using var scope = factory.Services.CreateScope();
        var authorization = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("sub", Guid.NewGuid().ToString()),
            new Claim("role", "authenticated"),
            new Claim("is_anonymous", "false"),
            new Claim(ClaimTypes.Role, "Admin")
        }, "TestAuthentication"));
        var resource = new ModerationCase(Guid.NewGuid(), Guid.NewGuid(), module, DateTimeOffset.UnixEpoch);
        var requirement = new AdminModulePermissionRequirement("moderation.case.read", module);

        Assert.True(principal.IsInRole("Admin"));
        var result = await authorization.AuthorizeAsync(principal, resource, new[] { requirement });
        Assert.False(result.Succeeded);
        Assert.True(result.Failure?.FailCalled);
    }

    [Fact]
    public async Task ProgramHost_AdminPermissions_DefaultToDenyAll()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var scope = factory.Services.CreateScope();

        var reader = scope.ServiceProvider
            .GetRequiredService<IAdminPermissionReader>();

        Assert.IsType<DenyAllAdminPermissionReader>(reader);

        foreach (var module in new[] { "Learning", "Hobbies", "Social" })
        {
            var allowed = await reader.HasPermissionAsync(
                "synthetic-reviewer",
                "moderation.case.read",
                module);

            Assert.False(allowed);
        }
    }

    [Fact]
    public void ProgramHost_RegistersBothAdminAuthorizationHandlers()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var scope = factory.Services.CreateScope();

        var handlers = scope.ServiceProvider
            .GetServices<IAuthorizationHandler>()
            .ToArray();

        Assert.Contains(
            handlers,
            h => h is AdminPermissionHandler);

        Assert.Contains(
            handlers,
            h => h is AdminModulePermissionHandler);
    }
}
