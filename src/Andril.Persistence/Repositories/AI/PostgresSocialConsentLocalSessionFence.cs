using System.Data;
using System.Data.Common;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Andril.Persistence.Repositories.AI;

/// <summary>
/// Local session-revocation fence for C02, held on the existing consent transaction.
/// This verifies the owned, unexpired local M2 session record only; it does not establish
/// current provider standing, conversation ownership, interaction intent or dispatch permission.
/// No production registration or database privileges are granted by this component.
/// </summary>
public sealed class PostgresSocialConsentLocalSessionFence(ICurrentUser currentUser, Func<Guid?> verifiedSession)
{
    public async Task<bool> VerifyAsync(SocialDbContext database, Guid accountId, Guid sessionId,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        token.ThrowIfCancellationRequested();
        if (!currentUser.IsAuthenticated || currentUser.UserId is not Guid subject ||
            subject == Guid.Empty || accountId == Guid.Empty || sessionId == Guid.Empty ||
            verifiedSession() != sessionId)
            return false;

        var transaction = database.Database.CurrentTransaction?.GetDbTransaction();
        if (transaction is null || transaction.IsolationLevel != IsolationLevel.ReadCommitted ||
            transaction.Connection is not DbConnection connection || connection.State != ConnectionState.Open)
            return false;

        // Read-only, non-owner runtime identity; do not grant privileges or use a fallback connection.
        await using (var guard = PostgresAuthorityRegistry.Command(connection, transaction, """
            SELECT NOT EXISTS (
                SELECT 1 FROM pg_roles WHERE rolname IN (current_user,session_user)
                  AND (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole))
              AND (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                WHERE ((n.nspname='andril_identity' AND c.relname='accounts')
                    OR (n.nspname='andril_security_authority' AND c.relname='sessions'))
                  AND c.relkind='r' AND c.relrowsecurity AND row_security_active(c.oid)
                  AND NOT pg_has_role(current_user,c.relowner,'MEMBER')
                  AND NOT pg_has_role(session_user,c.relowner,'MEMBER')
                  AND has_schema_privilege(current_user,n.oid,'USAGE')
                  AND has_table_privilege(current_user,c.oid,'SELECT')
                  AND NOT has_table_privilege(current_user,c.oid,'INSERT,UPDATE,DELETE,TRUNCATE')
                  AND NOT has_any_column_privilege(current_user,c.oid,'INSERT,UPDATE')
                  AND NOT has_table_privilege(session_user,c.oid,'INSERT,UPDATE,DELETE,TRUNCATE')
                  AND NOT has_any_column_privilege(session_user,c.oid,'INSERT,UPDATE'))=2
              AND coalesce(NOT has_function_privilege(current_user,
                to_regprocedure('andril_security_authority.apply_session_event(uuid,uuid,uuid,uuid,text,bigint,timestamptz,text,text,text)'),'EXECUTE'),false)
              AND coalesce(NOT has_function_privilege(session_user,
                to_regprocedure('andril_security_authority.apply_session_event(uuid,uuid,uuid,uuid,text,bigint,timestamptz,text,text,text)'),'EXECUTE'),false)
            """))
        {
            if (await guard.ExecuteScalarAsync(token) is not true) return false;
        }

        // The same subject key as the M2 session event writer; held until this
        // consent transaction completes, not merely until this method returns.
        await using (var fence = PostgresAuthorityRegistry.Command(connection, transaction,
            "SELECT pg_advisory_xact_lock_shared(hashtextextended(@subjectText,0))"))
        {
            Add(fence, "subjectText", subject.ToString("D"));
            await fence.ExecuteNonQueryAsync(token);
        }

        string previousSubject, previousAccount, previousRead;
        await using (var scope = PostgresAuthorityRegistry.Command(connection, transaction, """
            SELECT coalesce(current_setting('andril.subject',true),''),
                coalesce(current_setting('andril.account',true),''),
                coalesce(current_setting('andril.authority_read',true),'')
            """))
        await using (var reader = await scope.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token)) return false;
            previousSubject = reader.GetString(0);
            previousAccount = reader.GetString(1);
            previousRead = reader.GetString(2);
        }

        // Do not replace an existing, different identity scope.
        if ((previousSubject.Length != 0 && previousSubject != subject.ToString("D")) ||
            (previousAccount.Length != 0 && previousAccount != accountId.ToString("D")))
            return false;

        await SetScopeAsync(connection, transaction, subject.ToString("D"), accountId.ToString("D"), "session", token);
        bool valid;
        await using (var read = PostgresAuthorityRegistry.Command(connection, transaction, """
            SELECT EXISTS (
                SELECT 1 FROM andril_identity.accounts a
                JOIN andril_security_authority.sessions s ON s.account_id=a.id
                WHERE a.id=@account AND a.supabase_user_id=@subject AND s.session_id=@session
                  AND s.revoked_at IS NULL AND s.invalidated_at IS NULL
                  AND s.expires_at IS NOT NULL AND isfinite(s.expires_at)
                  AND s.expires_at>clock_timestamp() AND s.revision>0)
            """))
        {
            Add(read, "account", accountId);
            Add(read, "subject", subject);
            Add(read, "session", sessionId);
            valid = await read.ExecuteScalarAsync(token) is true;
        }
        // Scope is transaction-local; restore prior settings on success or denial.
        // An exception/cancellation must abort the caller's transaction.
        await SetScopeAsync(connection, transaction, previousSubject, previousAccount, previousRead, token);
        return valid;
    }

    private static async Task SetScopeAsync(DbConnection connection, DbTransaction transaction,
        string subject, string account, string read, CancellationToken token)
    {
        await using var command = PostgresAuthorityRegistry.Command(connection, transaction, """
            SELECT set_config('andril.subject',@subject,true),set_config('andril.account',@account,true),
                set_config('andril.authority_read',@read,true)
            """);
        Add(command, "subject", subject); Add(command, "account", account); Add(command, "read", read);
        await command.ExecuteNonQueryAsync(token);
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
