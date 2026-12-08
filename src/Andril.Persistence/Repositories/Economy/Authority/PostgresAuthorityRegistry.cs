using System.Data;
using System.Data.Common;

namespace Andril.Persistence.Repositories.Economy.Authority;

// Methods operate on the caller's transaction; no connection/credential fallback.
// Writer connections must have only their separately granted routine permission.
// No caller-controlled HTTP endpoint or default writer registration exists.
internal static class PostgresAuthorityRegistry
{
    internal static async Task<long> ApplySessionAsync(DbConnection connection, DbTransaction transaction,
        Guid eventId, WalletAuthorityRequest request, string operation, long expectedRevision,
        DateTimeOffset? expiresAt, string providerCheckpoint, string actorReference, string decisionReference,
        CancellationToken token = default)
    {
        // The SECURITY DEFINER writer can have a different owner from Accounts
        // in development. Bind the existing subject-scoped session read policy
        // for lock_account's ownership lookup. The routine binds the subject
        // and account itself and still rejects a mismatched pair.
        await using (var scope = Command(connection, transaction,
            "SELECT set_config('andril.authority_read','session',true)"))
            await scope.ExecuteNonQueryAsync(token);
        await using var command = Command(connection, transaction,
            "SELECT andril_security_authority.apply_session_event(@event,@subject,@account,@session,@operation,@expected,@expiry,@checkpoint,@actor,@decision)");
        Add(command,"event",eventId); Add(command,"subject",request.Subject); Add(command,"account",request.Account);
        Add(command,"session",request.Session); Add(command,"operation",operation); Add(command,"expected",expectedRevision);
        var expiry = command.CreateParameter(); expiry.ParameterName="expiry"; expiry.DbType=DbType.DateTimeOffset;
        expiry.Value=expiresAt is { } value ? value.ToUniversalTime() : DBNull.Value; command.Parameters.Add(expiry);
        Add(command,"checkpoint",providerCheckpoint); Add(command,"actor",actorReference); Add(command,"decision",decisionReference);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token));
    }

    internal static async Task<long> ApplyEligibilityAsync(DbConnection connection, DbTransaction transaction,
        Guid eventId, Guid subject, Guid account, bool allowed, long expectedRevision,
        string actorReference, string decisionReference, CancellationToken token = default)
    {
        await using var command = Command(connection, transaction,
            "SELECT andril_security_authority.apply_eligibility_event(@event,@subject,@account,@allowed,@expected,@actor,@decision)");
        Add(command,"event",eventId); Add(command,"subject",subject); Add(command,"account",account);
        Add(command,"allowed",allowed); Add(command,"expected",expectedRevision);
        Add(command,"actor",actorReference); Add(command,"decision",decisionReference);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token));
    }

    internal static async Task<(SessionAuthorityObservation? Session, AccountAuthorityObservation? Account)> ReadAsync(
        DbConnection connection, DbTransaction transaction, WalletAuthorityRequest request, bool confirmed,
        CancellationToken token = default)
    {
        await using(var guard=Command(connection,transaction,"""
            SELECT EXISTS(SELECT 1 FROM pg_roles WHERE rolname IN (current_user,session_user)
              AND (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole))
            OR EXISTS(SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
              WHERE (n.nspname='andril_security_authority' OR (n.nspname='andril_economy' AND c.relname='coin_wallets')
                OR (n.nspname='andril_identity' AND c.relname IN ('accounts','account_owner_states')))
              AND c.relkind='r' AND (pg_has_role(current_user,c.relowner,'MEMBER') OR pg_has_role(session_user,c.relowner,'MEMBER')))
            OR has_table_privilege(current_user,'andril_security_authority.sessions','INSERT,UPDATE,DELETE,TRUNCATE')
            OR has_table_privilege(current_user,'andril_security_authority.wallet_read_eligibility','INSERT,UPDATE,DELETE,TRUNCATE')
            OR has_table_privilege(current_user,'andril_economy.coin_wallets','INSERT,UPDATE,DELETE,TRUNCATE')
            OR has_function_privilege(current_user,'andril_security_authority.apply_session_event(uuid,uuid,uuid,uuid,text,bigint,timestamptz,text,text,text)','EXECUTE')
            OR has_function_privilege(current_user,'andril_security_authority.apply_eligibility_event(uuid,uuid,uuid,boolean,bigint,text,text)','EXECUTE')
            """))
            if(await guard.ExecuteScalarAsync(token) is not false)
                throw new FinancialContractException("runtime_role_contract");
        // Same key as the existing lifecycle writer; compatible readers coexist.
        await using (var scope = Command(connection,transaction,"""
            SELECT pg_advisory_xact_lock_shared(hashtextextended(@subjectText,0)),
              set_config('andril.subject',@subjectText,true),set_config('andril.account',@accountText,true),
              set_config('andril.authority_session',@sessionText,true),set_config('andril.authority_read','wallet',true)
            """))
        {
            Add(scope,"subjectText",request.Subject.ToString()); Add(scope,"accountText",request.Account.ToString());
            Add(scope,"sessionText",request.Session.ToString());
            await scope.ExecuteNonQueryAsync(token);
        }
        await using var command = Command(connection,transaction,"""
            SELECT s.expires_at,s.revoked_at,s.invalidated_at,s.revision,l.state,l.revision,e.wallet_read_allowed,e.revision
            FROM andril_identity.accounts a
            JOIN andril_identity.account_owner_states l ON l.account_id=a.id
            JOIN andril_security_authority.wallet_read_eligibility e ON e.account_id=a.id
            JOIN andril_security_authority.sessions s ON s.account_id=a.id AND s.session_id=@session
            WHERE a.id=@account AND a.supabase_user_id=@subject
            """);
        Add(command,"subject",request.Subject); Add(command,"account",request.Account); Add(command,"session",request.Session);
        // The shared subject fence, not row update privilege, protects these reads.
        // All authorized local authority writers take the matching exclusive fence.
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return (null,null);
        var sessionRevision=reader.GetInt64(3); var lifecycleRevision=reader.GetInt64(5); var eligibilityRevision=reader.GetInt64(7);
        var session = new SessionAuthorityObservation(request.Subject,request.Account,request.Session,
            reader.IsDBNull(0) ? DateTimeOffset.MinValue : reader.GetFieldValue<DateTimeOffset>(0),
            !reader.IsDBNull(1)||!reader.IsDBNull(2),sessionRevision,sessionRevision);
        var account = new AccountAuthorityObservation(request.Subject,request.Account,reader.GetString(4),confirmed,
            reader.GetBoolean(6),lifecycleRevision,lifecycleRevision,eligibilityRevision,eligibilityRevision);
        return (session,account);
    }

    internal static DbCommand Command(DbConnection connection, DbTransaction transaction, string text)
    {
        if (connection.State!=ConnectionState.Open || !ReferenceEquals(transaction.Connection,connection)
            || transaction.IsolationLevel!=IsolationLevel.ReadCommitted)
            throw new FinancialContractException("authority_transaction_contract");
        var command=connection.CreateCommand(); command.Transaction=transaction; command.CommandText=text;
        return command;
    }

    private static void Add(DbCommand command,string name,object value)
    { var parameter=command.CreateParameter(); parameter.ParameterName=name; parameter.Value=value; command.Parameters.Add(parameter); }
}
