using Andril.API.Authorization.Admin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Authorization.Admin;

public sealed class AdminProgramHostAuthorizationTests
{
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
