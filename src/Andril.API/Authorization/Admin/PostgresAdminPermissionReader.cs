using Andril.API.Authentication;
using Andril.Common.Accounts.Onboarding;
using Andril.Shared.Authentication;
using Npgsql;

namespace Andril.API.Authorization.Admin;

/// <summary>
/// Optional trusted read path. NOT registered in the host until independently reviewed
/// current-session MFA evidence, restricted DB role and migration are provisioned.
/// An existing verified subject is the ONLY identity source; grant data is not identity.
/// </summary>
public sealed class PostgresAdminPermissionReader(
    IAdminCurrentMfaEvidenceReader mfa,
    ICurrentUser currentUser,
    IOnboardingIdentity identity,
    IHttpContextAccessor accessor,
    IConfiguration configuration) : IAdminPermissionReader
{
    public async Task<bool> HasPermissionAsync(string verifiedSubject, string permission,
        string? moduleScope, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Guid.TryParse(verifiedSubject, out var subject) || subject == Guid.Empty ||
            !AdminGrantPermission.IsValid(permission) ||
            (moduleScope is not null && !AdminModuleScope.IsValid(moduleScope)) ||
            !currentUser.IsAuthenticated || currentUser.UserId != subject ||
            !identity.IsConfirmedFor(subject) ||
            VerifiedUserSubject.GetId(accessor.HttpContext?.User) != subject)
            return false;

        try
        {
            // Must be a fresh check bound to the SAME provider-verified session.
            if (!await mfa.HasCurrentMfaAsync(subject, cancellationToken)) return false;
            if (VerifiedUserSubject.GetId(accessor.HttpContext?.User) != subject ||
                currentUser.UserId != subject || !identity.IsConfirmedFor(subject)) return false;

            var source = configuration.GetConnectionString("AndrilAccounts");
            if (string.IsNullOrWhiteSpace(source)) return false;
            var settings = new NpgsqlConnectionStringBuilder(source)
            { IncludeErrorDetail = false, PersistSecurityInfo = false };
            if (string.IsNullOrWhiteSpace(settings.Host) ||
                string.IsNullOrWhiteSpace(settings.Username) ||
                (settings.Host is not ("127.0.0.1" or "localhost" or "::1") &&
                 settings.SslMode != SslMode.VerifyFull)) return false;

            await using var db = new NpgsqlConnection(settings.ConnectionString);
            await db.OpenAsync(cancellationToken);
            await using var tx = await db.BeginTransactionAsync(cancellationToken);
            await AdminRuntimeDatabaseRole.BindAsync(db, tx, configuration, cancellationToken);
            await using var cmd = new NpgsqlCommand(
                "SELECT andril_identity.admin_permission_current(@subject, @permission, @scope)", db, tx);
            cmd.Parameters.AddWithValue("subject", subject);
            cmd.Parameters.AddWithValue("permission", permission);
            cmd.Parameters.AddWithValue("scope", moduleScope ?? "");
            var allowed = await cmd.ExecuteScalarAsync(cancellationToken) is true;
            await tx.RollbackAsync(cancellationToken);
            // Never accept a grant from an actor or account that changed while awaiting I/O.
            return allowed && VerifiedUserSubject.GetId(accessor.HttpContext?.User) == subject &&
                currentUser.UserId == subject && identity.IsConfirmedFor(subject) &&
                await mfa.HasCurrentMfaAsync(subject, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
    }
}
