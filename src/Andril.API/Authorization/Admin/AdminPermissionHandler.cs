using Andril.API.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace Andril.API.Authorization.Admin;

/// <summary>
/// Checks account-scoped Admin permissions using trusted grants.
/// Not suitable for module/resource-scoped actions without additional checks.
/// </summary>
public sealed class AdminPermissionHandler(
    IAdminPermissionReader permissionReader)
    : AuthorizationHandler<AdminPermissionRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        AdminPermissionRequirement requirement)
    {
        var identity = context.User.Identity;
        if (VerifiedUserSubject.GetId(context.User) is not Guid subjectId)
        {
            context.Fail();
            return;
        }

        try
        {
            var permitted = await permissionReader.HasPermissionAsync(
                subjectId.ToString("D"),
                requirement.Permission,
                moduleScope: null);

            if (permitted && ReferenceEquals(context.User.Identity, identity) &&
                VerifiedUserSubject.GetId(context.User) == subjectId)
                context.Succeed(requirement);
            else
                context.Fail();
        }
        catch (Exception)
        {
            context.Fail();
        }
    }
}
