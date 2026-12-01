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
        if (request is null || !request.IsValid(now)) return AdminGrantMutationResult.Denied;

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
            // Serialize all admin grant mutations until a higher-throughput reviewed per-key scheme exists.
            await using (var lockTable = new NpgsqlCommand(
                "LOCK TABLE andril_identity.admin_permission_grants IN SHARE ROW EXCLUSIVE MODE", connection, tx))
                await lockTable.ExecuteNonQueryAsync(cancellationToken);

            if (!await HasAuthorityAsync(operatorId, privilege, request.ModuleScope, cancellationToken))
                return AdminGrantMutationResult.Denied;

            var scope = request.ModuleScope ?? "";
            var intent = ComputeIntentHash(operatorId, request);
            await using (var prior = new NpgsqlCommand(
                "SELECT intent_hash FROM andril_identity.admin_permission_grant_audit WHERE request_key=@request_key",
                connection, tx))
            {
                prior.Parameters.AddWithValue("request_key", request.RequestKey);
                var existing = await prior.ExecuteScalarAsync(cancellationToken);
                if (existing is string old)
                    return old == intent ? AdminGrantMutationResult.Replayed : AdminGrantMutationResult.Conflict;
            }

            // The target must already exist in the canonical M2 account root.
            await using (var exists = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM andril_identity.accounts WHERE supabase_user_id=@target)",
                connection, tx))
            {
                exists.Parameters.AddWithValue("target", request.TargetSubject);
                if (await exists.ExecuteScalarAsync(cancellationToken) is not true)
                    return AdminGrantMutationResult.Denied;
            }

            long revision;
            if (request.Kind == AdminGrantChangeKind.Grant)
            {
                await using var cmd = new NpgsqlCommand("""
                    INSERT INTO andril_identity.admin_permission_grants
                    (subject_id, permission, module_scope, active, revision, granted_at_utc, expires_at_utc, revoked_at_utc)
                    VALUES (@target,@permission,@scope,true,1,@time,@expiry,NULL)
                    ON CONFLICT (subject_id,permission,module_scope)
                    DO UPDATE SET active=true, revision=andril_identity.admin_permission_grants.revision+1,
                        granted_at_utc=EXCLUDED.granted_at_utc, expires_at_utc=EXCLUDED.expires_at_utc,
                        revoked_at_utc=NULL
                    RETURNING revision
                    """, connection, tx);
                cmd.Parameters.AddWithValue("target", request.TargetSubject);
                cmd.Parameters.AddWithValue("permission", request.Permission);
                cmd.Parameters.AddWithValue("scope", scope);
                cmd.Parameters.AddWithValue("time", now);
                cmd.Parameters.AddWithValue("expiry", request.ExpiresAtUtc!.Value.ToUniversalTime());
                revision = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken));
            }
            else
            {
                await using var cmd = new NpgsqlCommand("""
                    UPDATE andril_identity.admin_permission_grants
                       SET active=false, revoked_at_utc=@time, revision=revision+1
                     WHERE subject_id=@target AND permission=@permission AND module_scope=@scope
                       AND active AND revoked_at_utc IS NULL
                    RETURNING revision
                    """, connection, tx);
                cmd.Parameters.AddWithValue("target", request.TargetSubject);
                cmd.Parameters.AddWithValue("permission", request.Permission);
                cmd.Parameters.AddWithValue("scope", scope);
                cmd.Parameters.AddWithValue("time", now);
                var result = await cmd.ExecuteScalarAsync(cancellationToken);
                if (result is null) return AdminGrantMutationResult.Denied;
                revision = Convert.ToInt64(result);
            }

            await using (var audit = new NpgsqlCommand("""
                INSERT INTO andril_identity.admin_permission_grant_audit
                    (request_key,subject_id,operator_subject_id,permission,module_scope,operation,
                     intent_hash,resulting_revision,recorded_at_utc)
                VALUES (@request_key,@target,@operator,@permission,@scope,@operation,
                        @intent_hash,@revision,@time)
                """, connection, tx))
            {
                audit.Parameters.AddWithValue("request_key", request.RequestKey);
                audit.Parameters.AddWithValue("target", request.TargetSubject);
                audit.Parameters.AddWithValue("operator", operatorId);
                audit.Parameters.AddWithValue("permission", request.Permission);
                audit.Parameters.AddWithValue("scope", scope);
                audit.Parameters.AddWithValue("operation", request.Kind.ToString());
                audit.Parameters.AddWithValue("intent_hash", intent);
                audit.Parameters.AddWithValue("revision", revision);
                audit.Parameters.AddWithValue("time", now);
                await audit.ExecuteNonQueryAsync(cancellationToken);
            }
            // Do not publish a grant when current verified session/MFA changed mid-transaction.
            if (!await HasAuthorityAsync(operatorId, privilege, request.ModuleScope, cancellationToken))
                return AdminGrantMutationResult.Denied;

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
