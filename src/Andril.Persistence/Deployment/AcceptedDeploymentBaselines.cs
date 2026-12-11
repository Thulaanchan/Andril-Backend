namespace Andril.Persistence.Deployment;

/// <summary>
/// Reviewed deployment baselines that can lag compiled EF migration IDs until an external
/// accepted-input manifest is renewed by directors. Compiled inventory is always derived
/// from <see cref="DatabaseDeploymentPlan"/> at runtime.
/// </summary>
public static class AcceptedDeploymentBaselines
{
    /// <summary>Local rehearsal input manifest reviewed count (not compiled source total).</summary>
    public const int LocalRehearsalInputMigrationCount = 92;

    /// <summary>Hosted deployment accepted-input manifest reviewed count (director-approved 2026-12-11 baseline).</summary>
    public const int HostedInputManifestMigrationCount = 111;

    /// <summary>
    /// Accounts track count after the reviewed Admin grant correction delta
    /// (<see cref="AdminGrantCorrectionDeployment.MigrationId"/>).
    /// </summary>
    public const int HostedAdminCorrectionInputMigrationCount =
        AdminGrantCorrectionDeployment.ReviewedMigrationCount;
}