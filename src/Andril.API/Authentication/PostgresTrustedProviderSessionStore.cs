using System.Data;
using Andril.Persistence.Repositories.Economy.Authority;
using Npgsql;

namespace Andril.API.Authentication;

// No registration/DI defaults. Compose only in the separately approved trusted
// synchronizer. Reader/writer capabilities remain separate and are checked live.
internal sealed class PostgresTrustedProviderSessionStore : ITrustedProviderSessionStore
{
    private readonly string readerConnection;
    private readonly string writerConnection;
    private readonly string expectedReader;
    private readonly string expectedWriter;

    internal PostgresTrustedProviderSessionStore(string readerConnection, string writerConnection)
        : this(readerConnection, writerConnection, "andril_session_revision_reader", "andril_session_authority_writer") { }

    // Explicit internal role binding also permits the existing disposable PG
    // fixture's randomized roles. Production composition uses fixed defaults.
    internal PostgresTrustedProviderSessionStore(string readerConnection, string writerConnection,
        string expectedReader, string expectedWriter)
    {
        if (string.IsNullOrWhiteSpace(expectedReader) || string.IsNullOrWhiteSpace(expectedWriter) || expectedReader == expectedWriter)
            throw new InvalidOperationException("Distinct role bindings required.");
        this.expectedReader = expectedReader; this.expectedWriter = expectedWriter;
        this.readerConnection = SafeConnection(readerConnection);
        this.writerConnection = SafeConnection(writerConnection);
        var read = new NpgsqlConnectionStringBuilder(this.readerConnection);
        var write = new NpgsqlConnectionStringBuilder(this.writerConnection);
        static string ProjectSuffix(string? user) => user is not null && user.IndexOf('.') is var i && i >= 0 ? user[i..] : "";
        if (read.Host != write.Host || read.Port != write.Port || read.Database != write.Database || read.Username == write.Username
            || ProjectSuffix(read.Username) != ProjectSuffix(write.Username))
            throw new InvalidOperationException("Session reader and writer must be separate approved capabilities on the same database.");
    }

    internal static string SafeConnection(string value)
    {
        var settings = new NpgsqlConnectionStringBuilder(value)
        { IncludeErrorDetail = false, PersistSecurityInfo = false, LogParameters = false };
        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.Database)
            || string.IsNullOrWhiteSpace(settings.Username)
            || (settings.Host is not ("127.0.0.1" or "localhost" or "::1") && settings.SslMode != SslMode.VerifyFull))
            throw new InvalidOperationException("An approved restricted VerifyFull session connection is required.");
        return settings.ConnectionString;
    }

    public async Task<LocalProviderSession?> ReadAsync(VerifiedProviderSession source, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(readerConnection);
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx))
            await readOnly.ExecuteNonQueryAsync(ct);
        await Guard(connection, tx, false, expectedReader, ct);
        await using (var scope = new NpgsqlCommand("""
            SELECT set_config('andril.subject',@subject,true),set_config('andril.account',@account,true),
                   set_config('andril.authority_read','session',true)
            """, connection, tx))
        {
            scope.Parameters.AddWithValue("subject", source.Subject.ToString());
            scope.Parameters.AddWithValue("account", source.Account.ToString());
            await scope.ExecuteNonQueryAsync(ct);
        }
        await using var command = new NpgsqlCommand("""
            SELECT revision,expires_at,revoked_at IS NOT NULL OR invalidated_at IS NOT NULL
            FROM andril_security_authority.sessions WHERE account_id=@account AND session_id=@session
            """, connection, tx);
        command.Parameters.AddWithValue("account", source.Account);
        command.Parameters.AddWithValue("session", source.Session);
        LocalProviderSession? result = null;
        await using (var row = await command.ExecuteReaderAsync(ct))
        {
            if (await row.ReadAsync(ct))
            {
                result = new(row.GetInt64(0), row.IsDBNull(1) ? null : row.GetFieldValue<DateTimeOffset>(1), row.GetBoolean(2));
                if (await row.ReadAsync(ct)) throw new InvalidOperationException("Ambiguous session authority.");
            }
        }
        await tx.RollbackAsync(ct);
        return result;
    }

    public async Task<long> ApplyAsync(ProviderSessionWrite write, Func<CancellationToken, Task<bool>> recheck, CancellationToken ct)
    {
        if (write.EventId == Guid.Empty || write.Owner.Subject == Guid.Empty || write.Owner.Account == Guid.Empty
            || write.Owner.Session == Guid.Empty || write.ExpectedRevision < 0 || write.ExpectedRevision == long.MaxValue
            || (write.Operation != "register" && write.Operation != "renew")
            || (write.Operation == "register" && write.ExpectedRevision != 0)
            || (write.Operation == "renew" && write.ExpectedRevision == 0))
            throw new InvalidOperationException("Untrusted session event.");
        await using var connection = new NpgsqlConnection(writerConnection);
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await Guard(connection, tx, true, expectedWriter, ct);
        var revision = await PostgresAuthorityRegistry.ApplySessionAsync(connection, tx, write.EventId, write.Owner,
            write.Operation, write.ExpectedRevision, write.ExpiresAt, write.Checkpoint,
            "trusted-provider-session-synchronizer", "verified-authentication-and-provider-projection", ct);
        // Existing routine holds the subject fence through this final source
        // read. Local lifecycle/termination writers must use the same fence.
        if (revision != write.ExpectedRevision + 1 || !await recheck(ct))
            throw new InvalidOperationException("Source changed during session synchronization; transaction rolled back.");
        ct.ThrowIfCancellationRequested();
        await tx.CommitAsync(ct);
        return revision;
    }

    private static async Task Guard(NpgsqlConnection connection, NpgsqlTransaction tx, bool writer, string role, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT current_user=@role AND session_user=current_user
              AND NOT EXISTS(SELECT 1 FROM pg_roles WHERE rolname IN(current_user,session_user)
                AND (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole OR rolreplication))
              AND NOT EXISTS(SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                WHERE ((n.nspname='andril_security_authority' AND c.relname IN ('sessions','change_audit'))
                    OR (n.nspname='andril_identity' AND c.relname IN ('accounts','account_owner_states')))
                  AND pg_has_role(current_user,c.relowner,'MEMBER'))
              AND NOT EXISTS(SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                WHERE ((n.nspname='andril_security_authority' AND c.relname IN ('sessions','change_audit'))
                    OR (n.nspname='andril_identity' AND c.relname IN ('accounts','account_owner_states')))
                  AND (has_table_privilege(current_user,c.oid,'INSERT,UPDATE,DELETE,TRUNCATE')
                    OR has_any_column_privilege(current_user,c.oid,'INSERT,UPDATE,REFERENCES')))
              AND has_function_privilege(current_user,
                'andril_security_authority.apply_session_event(uuid,uuid,uuid,uuid,text,bigint,timestamptz,text,text,text)', 'EXECUTE')=@writer
              AND NOT has_function_privilege(current_user,
                'andril_security_authority.apply_eligibility_event(uuid,uuid,uuid,boolean,bigint,text,text)', 'EXECUTE')
            """, connection, tx);
        command.Parameters.AddWithValue("role", role);
        command.Parameters.AddWithValue("writer", writer);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Session capability isolation failed.");
    }
}
