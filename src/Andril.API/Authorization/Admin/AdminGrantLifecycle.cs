using Andril.API.Authentication;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Andril.Common.Accounts.Onboarding;
using Andril.Shared.Authentication;
using Npgsql;

namespace Andril.API.Authorization.Admin;

/// <summary>Offline, explicit privileged operator lifecycle; NO routes or DI activation.
/// Needs independently reviewed current-session MFA and mutation policies.
/// Database role must have narrowly reviewed rights, never service/anon/client roles.
/// </summary>
public sealed class AdminGrantLifecycle(
    ICurrentUser currentUser,
    IOnboardingIdentity confirmed,
    IHttpContextAccessor http,
    IAdminCurrentMfaEvidenceReader mfa,
    IAdminGrantMutationAuthority authority,
    IConfiguration configuration,
    TimeProvider clock)
{
    public async Task<AdminGrantMutationResult> ExecuteAsync(
        AdminGrantChangeRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        if (request is null ||
            !request.IsValid(now) ||
            !ApprovedAdminPermissions.IsApproved(request.Permission, request.ModuleScope))
        {
            return AdminGrantMutationResult.Denied;
        }

        // Scope is exact: global grants (empty) never authorize a module-scoped permission.
        if (VerifiedUserSubject.GetId(http.HttpContext?.User) is not Guid operatorId ||
            operatorId == Guid.Empty || currentUser.UserId != operatorId ||
            !confirmed.IsConfirmedFor(operatorId)) return AdminGrantMutationResult.Denied;
        // No self-issuance: an operator cannot promote their own identity through this lifecycle.
        if (request.Kind == AdminGrantChangeKind.Grant && request.TargetSubject == operatorId)
            return AdminGrantMutationResult.Denied;

        var privilege = request.Kind == AdminGrantChangeKind.Grant
            ? "admin.grant.issue" : "admin.grant.revoke";
        try
        {
            if (!await HasAuthorityAsync(operatorId, privilege, request.ModuleScope, cancellationToken))
                return AdminGrantMutationResult.Denied;

            var source = configuration.GetConnectionString("AndrilAccounts");
            if (string.IsNullOrWhiteSpace(source)) return AdminGrantMutationResult.Unavailable;
            var options = new NpgsqlConnectionStringBuilder(source)
                { IncludeErrorDetail = false, PersistSecurityInfo = false, Pooling = false };
            if (string.IsNullOrWhiteSpace(options.Host) || string.IsNullOrWhiteSpace(options.Database) ||
                string.IsNullOrWhiteSpace(options.Username) ||
                (options.Host is not ("127.0.0.1" or "localhost" or "::1") &&
                 options.SslMode != SslMode.VerifyFull))
                return AdminGrantMutationResult.Unavailable;

            await using var connection = new NpgsqlConnection(options.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await AdminRuntimeDatabaseRole.BindAsync(connection, tx, configuration, cancellationToken);

            var scope = request.ModuleScope ?? "";
            var intent = ComputeIntentHash(operatorId, request);
            var expiresAt = request.ExpiresAtUtc?.ToUniversalTime();

            string? outcome = null;
            await using (var cmd = new NpgsqlCommand("""
                SELECT outcome, resulting_revision
                  FROM andril_identity.admin_apply_grant_change(
                    @request_key, @operator, @target, @permission, @scope,
                    @kind, @intent_hash, @now, @expires_at)
                """, connection, tx))
            {
                cmd.Parameters.AddWithValue("request_key", request.RequestKey);
                cmd.Parameters.AddWithValue("operator", operatorId);
                cmd.Parameters.AddWithValue("target", request.TargetSubject);
                cmd.Parameters.AddWithValue("permission", request.Permission);
                cmd.Parameters.AddWithValue("scope", scope);
                cmd.Parameters.AddWithValue("kind", request.Kind.ToString());
                cmd.Parameters.AddWithValue("intent_hash", intent);
                cmd.Parameters.AddWithValue("now", now);
                cmd.Parameters.Add("expires_at", NpgsqlTypes.NpgsqlDbType.TimestampTz).Value =
                    expiresAt.HasValue ? expiresAt.Value : DBNull.Value;

                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0))
                    outcome = reader.GetString(0);
            }

            if (outcome is not "Applied")
            {
                await tx.RollbackAsync(cancellationToken);
                return outcome switch
                {
                    "Replayed" => AdminGrantMutationResult.Replayed,
                    "Conflict" => AdminGrantMutationResult.Conflict,
                    _ => AdminGrantMutationResult.Denied
                };
            }

            // Do not publish a grant when current verified session/MFA changed mid-transaction.
            if (!await HasAuthorityAsync(operatorId, privilege, request.ModuleScope, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return AdminGrantMutationResult.Denied;
            }

            await tx.CommitAsync(cancellationToken);
            return AdminGrantMutationResult.Applied;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return AdminGrantMutationResult.Unavailable; }
    }

    private async Task<bool> HasAuthorityAsync(Guid subject, string permission, string? scope,
        CancellationToken token) =>
        VerifiedUserSubject.GetId(http.HttpContext?.User) == subject &&
        currentUser.UserId == subject && confirmed.IsConfirmedFor(subject) &&
        await mfa.HasCurrentMfaAsync(subject, token) &&
        await authority.CanMutateAsync(subject, permission, scope, token) &&
        VerifiedUserSubject.GetId(http.HttpContext?.User) == subject &&
        currentUser.UserId == subject && confirmed.IsConfirmedFor(subject);

    private static string ComputeIntentHash(Guid operatorId, AdminGrantChangeRequest req)
    {
        var intent = string.Join("\n", "ANDRIL_ADMIN_GRANT_V1",
            operatorId.ToString("D"), req.TargetSubject.ToString("D"), req.Permission,
            req.ModuleScope ?? "", req.Kind.ToString(),
            req.ExpiresAtUtc?.ToUniversalTime().ToString("O") ?? "");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(intent)));
    }
}

public enum AdminGrantMutationResult { Applied, Replayed, Denied, Conflict, Unavailable }
