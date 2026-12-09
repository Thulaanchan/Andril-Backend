using System.Data;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Andril.API.Authorization.Admin;

/// <summary>
/// Out-of-band, idempotent first-operator provisioning against an explicitly configured
/// PostgreSQL account root (`B04-T05`). Never mints real staff credentials, accepts
/// JWT role claims, or provisions additional operators once an active `admin.grant.issue` exists.
/// </summary>
public static class AdminBootstrapService
{
    public static readonly TimeSpan MaxBootstrapLifetime = TimeSpan.FromDays(7);

    public static async Task<AdminGrantMutationResult> BootstrapFirstOperatorAsync(
        string connectionString,
        Guid requestKey,
        Guid targetSubject,
        DateTimeOffset expiresAtUtc,
        TimeProvider? clock = null,
        CancellationToken cancellationToken = default,
        Guid? targetAccount = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var secret = Environment.GetEnvironmentVariable(SuperadminBootstrapTool.MasterSecretEnvVar);
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 32)
            return AdminGrantMutationResult.Denied;

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        if (requestKey == Guid.Empty ||
            targetSubject == Guid.Empty ||
            targetAccount == Guid.Empty ||
            expiresAtUtc <= now ||
            expiresAtUtc - now > MaxBootstrapLifetime ||
            expiresAtUtc == DateTimeOffset.MaxValue ||
            expiresAtUtc == DateTimeOffset.MinValue)
        {
            return AdminGrantMutationResult.Denied;
        }

        if (string.IsNullOrWhiteSpace(connectionString))
            return AdminGrantMutationResult.Unavailable;

        NpgsqlConnectionStringBuilder settings;
        try
        {
            settings = new NpgsqlConnectionStringBuilder(connectionString)
            {
                IncludeErrorDetail = false,
                PersistSecurityInfo = false,
                Pooling = false
            };
        }
        catch (ArgumentException)
        {
            return AdminGrantMutationResult.Unavailable;
        }

        if (string.IsNullOrWhiteSpace(settings.Host) ||
            string.IsNullOrWhiteSpace(settings.Database) ||
            string.IsNullOrWhiteSpace(settings.Username) ||
            (settings.Host is not ("127.0.0.1" or "localhost" or "::1") &&
             settings.SslMode != SslMode.VerifyFull))
        {
            return AdminGrantMutationResult.Unavailable;
        }

        var expiryUtc = expiresAtUtc.ToUniversalTime();
        var intentHash = ComputeBootstrapIntentHash(targetSubject, expiryUtc, targetAccount);

        try
        {
            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            if (targetAccount is { } account)
            {
                // The canonical function still checks the exact subject/account
                // join and Active state. This only binds the existing FORCE RLS
                // owner policy for the lifetime of this transaction.
                await using var scope = new NpgsqlCommand("""
                    SELECT set_config('andril.subject', @subject, true),
                           set_config('andril.account', @account, true)
                    """, connection, tx);
                scope.Parameters.AddWithValue("subject", targetSubject.ToString("D"));
                scope.Parameters.AddWithValue("account", account.ToString("D"));
                await scope.ExecuteNonQueryAsync(cancellationToken);
            }
            await using var cmd = new NpgsqlCommand("""
                SELECT outcome, resulting_revision
                  FROM andril_identity.admin_bootstrap_first_operator(
                    @request_key, @target_subject, @intent_hash, @now, @expires_at)
                """, connection, tx);
            cmd.Parameters.AddWithValue("request_key", requestKey);
            cmd.Parameters.AddWithValue("target_subject", targetSubject);
            cmd.Parameters.AddWithValue("intent_hash", intentHash);
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("expires_at", expiryUtc);

            string? outcome = null;
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                if (await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0))
                    outcome = reader.GetString(0);
            }

            if (outcome is "Applied")
            {
                await tx.CommitAsync(cancellationToken);
                return AdminGrantMutationResult.Applied;
            }

            await tx.RollbackAsync(cancellationToken);
            return outcome switch
            {
                "Replayed" => AdminGrantMutationResult.Replayed,
                "Conflict" => AdminGrantMutationResult.Conflict,
                _ => AdminGrantMutationResult.Denied
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return AdminGrantMutationResult.Unavailable;
        }
    }

    private static string ComputeBootstrapIntentHash(Guid targetSubject, DateTimeOffset expiryUtc, Guid? targetAccount)
    {
        var intent = string.Join("\n",
            "ANDRIL_ADMIN_BOOTSTRAP_V1",
            targetSubject.ToString("D"),
            "admin.grant.issue",
            "",
            expiryUtc.ToString("O"));
        if (targetAccount is { } account)
            intent += "\n" + account.ToString("D");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(intent)));
    }
}
