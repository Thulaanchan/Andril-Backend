using System.Data.Common;
using Andril.Common.Accounts;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using NpgsqlTypes;

namespace Andril.API.Authentication;

/// <summary>
/// Binds the middleware-confirmed subject to each Accounts command through a
/// separate issuer login. The Accounts runtime can select GUC values but cannot
/// mint the short-lived, backend-bound grant checked by restrictive RLS.
/// </summary>
internal sealed class AccountsRuntimeGrantInterceptor : DbCommandInterceptor
{
    private readonly IHttpContextAccessor _accessor;
    private readonly string? _issuerConnection;
    private readonly bool _runtime;
    private readonly HashSet<DbCommand> _active = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<NpgsqlConnection, Guid> _pendingTransactions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<NpgsqlConnection, (Guid Subject, Guid Token)> _boundTransactions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<NpgsqlConnection, int> _backendPids = new(ReferenceEqualityComparer.Instance);

    public AccountsRuntimeGrantInterceptor(IHttpContextAccessor accessor, IConfiguration configuration)
    {
        _accessor = accessor;
        var runtime = Parse(configuration.GetConnectionString("AndrilAccounts"));
        _runtime = Role(runtime.Username) == "andril_accounts_runtime";
        if (!_runtime) return;

        var issuer = Parse(configuration.GetConnectionString("AndrilAccountsGrantIssuer"));
        if (Role(issuer.Username) != "andril_accounts_grant_issuer"
            || !string.Equals(Suffix(runtime.Username), Suffix(issuer.Username), StringComparison.Ordinal)
            || !string.Equals(runtime.Host, issuer.Host, StringComparison.OrdinalIgnoreCase)
            || runtime.Port != issuer.Port
            || !string.Equals(runtime.Database, issuer.Database, StringComparison.Ordinal)
            || (runtime.Host is not ("localhost" or "127.0.0.1" or "::1")
                && (runtime.SslMode != SslMode.VerifyFull || issuer.SslMode != SslMode.VerifyFull
                    || string.IsNullOrWhiteSpace(runtime.RootCertificate)
                    || !string.Equals(runtime.RootCertificate, issuer.RootCertificate, StringComparison.OrdinalIgnoreCase))))
            throw new AccountStoreUnavailableException();
        _issuerConnection = issuer.ConnectionString;
    }

    private static NpgsqlConnectionStringBuilder Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new AccountStoreUnavailableException();
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(value)
            {
                IncludeErrorDetail = false,
                PersistSecurityInfo = false,
                LogParameters = false
            };
            if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.Database)
                || string.IsNullOrWhiteSpace(settings.Username)) throw new AccountStoreUnavailableException();
            return settings;
        }
        catch (ArgumentException) { throw new AccountStoreUnavailableException(); }
    }

    private static string Role(string? user) => user?.Split('.', 2)[0] ?? "";
    private static string Suffix(string? user)
    {
        if (user is null) return "";
        var index = user.IndexOf('.');
        return index < 0 ? "" : user[index..];
    }

    private Guid ConfirmedSubject()
    {
        var context = _accessor.HttpContext;
        var subject = VerifiedUserSubject.GetId(context?.User);
        if (subject is not Guid id || context?.Features.Get<ConfirmedIdentityFeature>()?.Subject != id)
            throw new AccountStoreUnavailableException();
        return id;
    }

    private async Task<Guid> IssueAsync(Guid subject, string? module, int backend, long? transactionId,
        CancellationToken ct)
    {
        await using var issuer = new NpgsqlConnection(_issuerConnection);
        await issuer.OpenAsync(ct);
        await using var issue = new NpgsqlCommand("""
            SELECT CASE WHEN current_user = 'andril_accounts_grant_issuer'
                 AND session_user = current_user
                 AND NOT rolsuper AND NOT rolbypassrls AND NOT rolcreatedb
                 AND NOT rolcreaterole AND NOT rolreplication
                THEN andril_identity.issue_runtime_operation_grant(@subject,@module,@pid,@txid)
                ELSE NULL END
            FROM pg_catalog.pg_roles WHERE rolname = current_user
            """, issuer);
        issue.Parameters.Add(new NpgsqlParameter("subject", NpgsqlDbType.Uuid) { Value = subject });
        issue.Parameters.Add(new NpgsqlParameter("module", NpgsqlDbType.Text) { Value = (object?)module ?? DBNull.Value });
        issue.Parameters.Add(new NpgsqlParameter("pid", NpgsqlDbType.Integer) { Value = backend });
        issue.Parameters.Add(new NpgsqlParameter("txid", NpgsqlDbType.Bigint) { Value = (object?)transactionId ?? DBNull.Value });
        return await issue.ExecuteScalarAsync(ct) is Guid token && token != Guid.Empty
            ? token : throw new AccountStoreUnavailableException();
    }

    private async Task<int> VerifyPinnedBackendPidAsync(NpgsqlConnection target, NpgsqlTransaction? transaction,
        CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT pg_backend_pid()", target, transaction);
        if (await cmd.ExecuteScalarAsync(ct) is not int pid || pid <= 0)
            throw new AccountStoreUnavailableException();
        if (_backendPids.TryGetValue(target, out var known) && known != pid)
            throw new AccountStoreUnavailableException();
        _backendPids[target] = pid;
        return pid;
    }

    internal async Task PreissueTransactionAsync(DbConnection connection, CancellationToken ct)
    {
        if (!_runtime) return;
        if (connection is not NpgsqlConnection target || target.State != System.Data.ConnectionState.Open)
            throw new AccountStoreUnavailableException();
        var subject = ConfirmedSubject();
        _boundTransactions.Remove(target);
        var pid = await VerifyPinnedBackendPidAsync(target, null, ct);
        _pendingTransactions[target] = await IssueAsync(subject, null, pid, null, ct);
    }

    internal void EndTransaction(DbConnection connection)
    {
        if (connection is NpgsqlConnection target)
        {
            _pendingTransactions.Remove(target);
            _boundTransactions.Remove(target);
        }
    }

    private async Task PrepareAsync(DbCommand command, CancellationToken ct)
    {
        if (!_runtime) return;
        var id = ConfirmedSubject();
        if (command.Connection is not NpgsqlConnection target || target.State != System.Data.ConnectionState.Open)
            throw new AccountStoreUnavailableException();

        var transaction = command.Transaction as NpgsqlTransaction;
        var token = Guid.Empty;
        if (transaction is null)
        {
            await using var scope = new NpgsqlCommand("""
                SELECT pg_backend_pid(),nullif(current_setting('andril.module',true),'')
                """, target);
            await using var reader = await scope.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new AccountStoreUnavailableException();
            var pid = reader.GetInt32(0);
            if (pid <= 0 || (_backendPids.TryGetValue(target, out var known) && known != pid))
                throw new AccountStoreUnavailableException();
            _backendPids[target] = pid;
            var module = reader.IsDBNull(1) ? null : reader.GetString(1);
            await reader.DisposeAsync();
            token = await IssueAsync(id, module, pid, null, ct);
        }
        var isFirstBind = false;
        if (transaction is not null)
        {
            isFirstBind = _pendingTransactions.Remove(target, out token);
            if (isFirstBind)
            {
                await VerifyPinnedBackendPidAsync(target, transaction, ct);
                _boundTransactions[target] = (id, token);
            }
            else if (!_boundTransactions.TryGetValue(target, out var bound) || bound.Subject != id)
                throw new AccountStoreUnavailableException();
            else token = bound.Token;

            var bindSql = isFirstBind
                ? """
                  SELECT CASE
                      WHEN set_config('andril.accounts_grant',@tokenText,@local) IS NOT NULL
                      THEN andril_identity.bind_runtime_operation_grant(
                          @token,@subject,nullif(current_setting('andril.module',true),''))
                      ELSE false
                  END
                  """
                : """
                  SELECT CASE
                      WHEN set_config('andril.accounts_grant',@tokenText,@local) IS NOT NULL
                      THEN CASE
                          WHEN andril_identity.runtime_grant_matches(
                              @subject,nullif(current_setting('andril.module',true),''))
                          THEN true
                          ELSE andril_identity.bind_runtime_operation_grant(
                              @token,@subject,nullif(current_setting('andril.module',true),''))
                      END
                      ELSE false
                  END
                  """;
            await using var bindTransaction = new NpgsqlCommand(bindSql, target, transaction);
            bindTransaction.Parameters.Add(new NpgsqlParameter("token", NpgsqlDbType.Uuid) { Value = token });
            bindTransaction.Parameters.Add(new NpgsqlParameter("tokenText", NpgsqlDbType.Text) { Value = token.ToString() });
            bindTransaction.Parameters.Add(new NpgsqlParameter("subject", NpgsqlDbType.Uuid) { Value = id });
            bindTransaction.Parameters.Add(new NpgsqlParameter("local", NpgsqlDbType.Boolean) { Value = true });
            if (await bindTransaction.ExecuteScalarAsync(ct) is not true)
                throw new AccountStoreUnavailableException();
        }
        else
        {
            await using var bind = new NpgsqlCommand("SELECT set_config('andril.accounts_grant',@token,@local)",
                target, null);
            bind.Parameters.AddWithValue("token", token.ToString());
            bind.Parameters.AddWithValue("local", false);
            await bind.ExecuteNonQueryAsync(ct);
        }
        _active.Add(command);
    }

    private async Task CleanupAsync(DbCommand command, CancellationToken ct)
    {
        if (!_active.Remove(command) || command.Connection is not NpgsqlConnection target
            || target.State != System.Data.ConnectionState.Open) return;
        try
        {
            await using var reset = new NpgsqlCommand("RESET andril.accounts_grant", target,
                command.Transaction as NpgsqlTransaction);
            await reset.ExecuteNonQueryAsync(ct);
        }
        catch
        {
            await target.CloseAsync();
            throw new AccountStoreUnavailableException();
        }
    }

    private void Cleanup(DbCommand command) => CleanupAsync(command, CancellationToken.None)
        .GetAwaiter().GetResult();

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        await PrepareAsync(command, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await PrepareAsync(command, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        await PrepareAsync(command, cancellationToken);
        return result;
    }

    public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command,
        CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await CleanupAsync(command, cancellationToken);
        return result;
    }

    public override async ValueTask<object?> ScalarExecutedAsync(DbCommand command,
        CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        await CleanupAsync(command, cancellationToken);
        return result;
    }

    public override InterceptionResult DataReaderDisposing(DbCommand command,
        DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        if (!_active.Contains(command)) return result;
        eventData.DataReader.Dispose();
        Cleanup(command);
        return InterceptionResult.Suppress();
    }

    public override async Task CommandFailedAsync(DbCommand command,
        CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        try { await CleanupAsync(command, cancellationToken); }
        catch (AccountStoreUnavailableException) { /* Connection was closed; preserve the original failure. */ }
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result) =>
        !_runtime ? result : throw new AccountStoreUnavailableException();

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command,
        CommandEventData eventData, InterceptionResult<int> result) =>
        !_runtime ? result : throw new AccountStoreUnavailableException();

    public override InterceptionResult<object> ScalarExecuting(DbCommand command,
        CommandEventData eventData, InterceptionResult<object> result) =>
        !_runtime ? result : throw new AccountStoreUnavailableException();
}
