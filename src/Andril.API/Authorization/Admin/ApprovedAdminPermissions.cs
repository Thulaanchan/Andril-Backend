namespace Andril.API.Authorization.Admin;

public enum AdminPermissionScopeRequirement
{
    GlobalOnly = 0,
    ModuleRequired = 1,
    GlobalOrModule = 2
}

/// <summary>
/// Authoritative approved permission vocabulary and scope constraints (`B04-T03`).
/// Arbitrary strings outside this reviewed catalog are rejected fail-closed.
/// </summary>
public static class ApprovedAdminPermissions
{
    private static readonly Dictionary<string, (AdminPermissionScopeRequirement Mode, string? FixedModule)> Catalog =
        new(StringComparer.Ordinal)
        {
            ["admin.grant.issue"] = (AdminPermissionScopeRequirement.GlobalOrModule, null),
            ["admin.grant.revoke"] = (AdminPermissionScopeRequirement.GlobalOrModule, null),
            ["admin.grant.read"] = (AdminPermissionScopeRequirement.GlobalOnly, null),
            ["admin.audit.read"] = (AdminPermissionScopeRequirement.GlobalOnly, null),
            ["system.health.read"] = (AdminPermissionScopeRequirement.GlobalOnly, null),
            ["users.standing.read"] = (AdminPermissionScopeRequirement.GlobalOnly, null),
            ["users.standing.restrict"] = (AdminPermissionScopeRequirement.GlobalOnly, null),
            ["finance.reconciliation.read"] = (AdminPermissionScopeRequirement.GlobalOnly, null),
            ["finance.reconciliation.resolve"] = (AdminPermissionScopeRequirement.GlobalOnly, null),
            ["learning.catalogue.publish"] = (AdminPermissionScopeRequirement.ModuleRequired, AdminModuleScope.Learning),
            ["hobbies.map.moderation"] = (AdminPermissionScopeRequirement.ModuleRequired, AdminModuleScope.Hobbies),
            ["moderation.case.read"] = (AdminPermissionScopeRequirement.ModuleRequired, null),
            ["moderation.case.assign"] = (AdminPermissionScopeRequirement.ModuleRequired, null),
            ["moderation.case.decide"] = (AdminPermissionScopeRequirement.ModuleRequired, null),
            ["safety.report.read"] = (AdminPermissionScopeRequirement.ModuleRequired, null),
            ["safety.ai.review"] = (AdminPermissionScopeRequirement.ModuleRequired, null),
            ["safety.enforcement.apply"] = (AdminPermissionScopeRequirement.ModuleRequired, null)
        };

    public static IReadOnlyCollection<string> All => Catalog.Keys;

    public static bool IsApproved(string? permission, string? moduleScope)
    {
        if (string.IsNullOrWhiteSpace(permission) || !AdminGrantPermission.IsValid(permission))
            return false;

        if (!Catalog.TryGetValue(permission, out var spec))
            return false;

        if (moduleScope is not null && !AdminModuleScope.IsValid(moduleScope))
            return false;

        return spec.Mode switch
        {
            AdminPermissionScopeRequirement.GlobalOnly => moduleScope is null,
            AdminPermissionScopeRequirement.ModuleRequired => moduleScope is not null &&
                (spec.FixedModule is null || string.Equals(moduleScope, spec.FixedModule, StringComparison.Ordinal)),
            AdminPermissionScopeRequirement.GlobalOrModule => true,
            _ => false
        };
    }
}
