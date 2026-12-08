using Andril.API.Authentication;
using Andril.Common.Accounts.Onboarding;
using Andril.Shared.Authentication;
using Npgsql;

namespace Andril.API.Authorization.Admin;

/// <summary>
/// Server-authoritative operator grant mutation check backed by current-session MFA,
/// verified identity standing, approved permission vocabulary, and exact PostgreSQL grant state (`B04-T03`).
/// </summary>
public sealed class PostgresAdminGrantMutationAuthority(
    IAdminCurrentMfaEvidenceReader mfa,
    ICurrentUser currentUser,
    IOnboardingIdentity confirmed,
    IHttpContextAccessor accessor,
    IConfiguration configuration) : IAdminGrantMutationAuthority
{
    public async Task<bool> CanMutateAsync(
        Guid verifiedOperatorSubject,
        string permission,
        string? moduleScope,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (verifiedOperatorSubject == Guid.Empty ||
            permission is not ("admin.grant.issue" or "admin.grant.revoke") ||
            !ApprovedAdminPermissions.IsApproved(permission, moduleScope) ||
            !currentUser.IsAuthenticated ||
            currentUser.UserId != verifiedOperatorSubject ||
            !confirmed.IsConfirmedFor(verifiedOperatorSubject) ||
            VerifiedUserSubject.GetId(accessor.HttpContext?.User) != verifiedOperatorSubject)
        {
            return false;
        }

        if (!await mfa.HasCurrentMfaAsync(verifiedOperatorSubject, cancellationToken))
            return false;

        var source = configuration.GetConnectionString("AndrilAccounts");
        if (string.IsNullOrWhiteSpace(source))
            return false;

        NpgsqlConnectionStringBuilder settings;
        try
        {
            settings = new NpgsqlConnectionStringBuilder(source)
            {
                IncludeErrorDetail = false,
                PersistSecurityInfo = false
            };
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(settings.Host) ||
            string.IsNullOrWhiteSpace(settings.Username) ||
            (settings.Host is not ("127.0.0.1" or "localhost" or "::1") &&
             settings.SslMode != SslMode.VerifyFull))
        {
            return false;
        }

        try
        {
            await using var db = new NpgsqlConnection(settings.ConnectionString);
            await db.OpenAsync(cancellationToken);
            await using var tx = await db.BeginTransactionAsync(cancellationToken);
            await AdminRuntimeDatabaseRole.BindAsync(db, tx, configuration, cancellationToken);
            await using var cmd = new NpgsqlCommand(
                "SELECT andril_identity.admin_permission_current(@subject, @permission, @scope)", db, tx);
            cmd.Parameters.AddWithValue("subject", verifiedOperatorSubject);
            cmd.Parameters.AddWithValue("permission", permission);
            cmd.Parameters.AddWithValue("scope", moduleScope ?? "");
            var allowed = await cmd.ExecuteScalarAsync(cancellationToken) is true;
            await tx.RollbackAsync(cancellationToken);

            return allowed &&
                VerifiedUserSubject.GetId(accessor.HttpContext?.User) == verifiedOperatorSubject &&
                currentUser.UserId == verifiedOperatorSubject &&
                confirmed.IsConfirmedFor(verifiedOperatorSubject) &&
                await mfa.HasCurrentMfaAsync(verifiedOperatorSubject, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
