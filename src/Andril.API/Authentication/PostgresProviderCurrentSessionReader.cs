using System.Data;
using System.Text.RegularExpressions;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Npgsql;

namespace Andril.API.Authentication;

// Reads an explicitly provisioned owner-authoritative projection. This does not
// create hosted functions, grant auth-table access, infer policy from a timestamp,
// or pretend Supabase exposes an introspection API that it does not provide.
internal sealed class PostgresProviderCurrentSessionReader(IConfiguration configuration,
    Microsoft.AspNetCore.Hosting.IWebHostEnvironment environment) : IProviderCurrentSessionReader
{
    internal static bool IsConfigured(IConfiguration configuration, bool isDevelopment = false)
    {
        try
        {
            var source = configuration.GetConnectionString("FinancialSessionAuthority");
            var projection = configuration["FinancialAuthority:ProviderSessionProjection"];
            var issuer = configuration["FinancialAuthority:ProviderIssuer"];
            var auth = configuration.GetSection("SupabaseAuth").Get<SupabaseAuthOptions>() ?? new();
            if (string.IsNullOrWhiteSpace(source) || projection is null
                || !Regex.IsMatch(projection,@"\A[a-z_][a-z0-9_]*\.[a-z_][a-z0-9_]*\z",RegexOptions.CultureInvariant)
                || projection.Split('.').Any(part=>part.Length>63)
                || !auth.TryGetIssuer(out var expected, isDevelopment) || issuer!=expected) return false;
            var settings = new NpgsqlConnectionStringBuilder(source);
            return !string.IsNullOrWhiteSpace(settings.Host) && !string.IsNullOrWhiteSpace(settings.Database)
                && !string.IsNullOrWhiteSpace(settings.Username)
                && (settings.Host is "127.0.0.1" or "localhost" or "::1" || settings.SslMode==SslMode.VerifyFull);
        }
        catch (ArgumentException) { return false; }
    }

    public async Task<ProviderCurrentSession> ReadAsync(Guid subject, Guid session, CancellationToken token)
    {
        try { return await ReadCoreAsync(subject,session,token); }
        catch(Exception e) when(e is InvalidCastException or IndexOutOfRangeException or InvalidOperationException or FormatException)
        { throw new FinancialContractException("provider_session_contract"); }
    }

    private async Task<ProviderCurrentSession> ReadCoreAsync(Guid subject, Guid session, CancellationToken token)
    {
        if (!IsConfigured(configuration, environment.IsDevelopment())) throw new FinancialContractException("provider_session_contract");
        var settings = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("FinancialSessionAuthority"))
        { IncludeErrorDetail=false, PersistSecurityInfo=false };
        var parts=configuration["FinancialAuthority:ProviderSessionProjection"]!.Split('.');
        await using var connection=new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,token);
        await using (var readOnly=new NpgsqlCommand("SET TRANSACTION READ ONLY",connection,transaction))
            await readOnly.ExecuteNonQueryAsync(token);
        await using(var guard=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_roles WHERE rolname IN(current_user,session_user) AND (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole))",connection,transaction))
            if(await guard.ExecuteScalarAsync(token) is not false)
                throw new FinancialContractException("provider_role_contract");
        // Only validated operator configuration is interpolated, never HTTP data.
        await using var command=new NpgsqlCommand($"SELECT subject_id,session_id,issuer,valid,valid_until,checkpoint FROM \"{parts[0]}\".\"{parts[1]}\"(@subject,@session)",connection,transaction);
        command.Parameters.AddWithValue("subject",subject); command.Parameters.AddWithValue("session",session);
        ProviderCurrentSession result;
        await using (var reader=await command.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token) || new[]{0,1,2,3,5}.Any(reader.IsDBNull)
                || reader.GetGuid(0)!=subject || reader.GetGuid(1)!=session
                || reader.GetString(2)!=configuration["FinancialAuthority:ProviderIssuer"])
                throw new FinancialContractException("provider_session_contract");
            result=new(subject,session,reader.GetBoolean(3),reader.IsDBNull(4)?null:reader.GetFieldValue<DateTimeOffset>(4),reader.GetString(5));
            // NULL denotes no finite additional provider-policy horizon only
            // after a positive current-policy result; JWT/local expiry still
            // bound this request. It never substitutes for unknown policy.
            if (string.IsNullOrWhiteSpace(result.Checkpoint) || result.Checkpoint.Length>160 || result.Checkpoint.Any(char.IsControl)
                || result.ValidUntil==DateTimeOffset.MaxValue
                || result.ValidUntil==DateTimeOffset.MinValue || await reader.ReadAsync(token))
                throw new FinancialContractException("provider_session_contract");
        }
        await transaction.CommitAsync(token);
        return result;
    }
}
