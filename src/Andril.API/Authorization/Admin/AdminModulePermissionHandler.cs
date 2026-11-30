using Andril.API.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace Andril.API.Authorization.Admin;

/// <summary>
/// Evaluates module-scoped Admin permissions using trusted grants.
/// This handler does not replace target/resource-level authorization.
/// </summary>
public sealed class AdminModulePermissionHandler(
    IAdminPermissionReader permissionReader)
    : AuthorizationHandler<AdminModulePermissionRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        AdminModulePermissionRequirement requirement)
    {
        var identity = context.User.Identity;
        if (VerifiedUserSubject.GetId(context.User) is not Guid subjectId ||
            !AdminModuleScope.IsValid(requirement.ModuleScope))
        {
            context.Fail();
            return;
        }

        try
        {
            var permitted = await permissionReader.HasPermissionAsync(
                subjectId.ToString("D"),
                requirement.Permission,
                requirement.ModuleScope);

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
