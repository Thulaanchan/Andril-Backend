using System.Data.Common;
using Andril.API.Authorization.Hobbies;
using Andril.API.Extensions;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;

namespace Andril.API.Integrations.Hobbies;

/// <summary>
/// Resolves the active Hobbies owner strictly inside the active transaction after verifying
/// authenticated caller identity and PostgreSQL RLS session GUC synchronization.
/// </summary>
internal sealed class AccountBackedMapSubmissionTransactionAuthorization(
    IHttpContextAccessor httpContextAccessor,
    IGalleryActorContext actorContext) : IMapSubmissionTransactionAuthorization
{
    public async Task<Guid?> ResolveActiveHobbiesOwnerAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();

        var context = httpContextAccessor.HttpContext;
        if (context is null)
            return null;

        var actor = await HobbiesRuntimeSqlSessionHelper.ResolveAndBindActorAsync(
            context, actorContext, cancellationToken);
        if (actor is null || !actor.IsActive || !string.Equals(actor.Module, "Hobbies", StringComparison.Ordinal)
            || actor.ModuleProfileId == Guid.Empty)
        {
            return null;
        }

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT set_config('andril.hobbies_profile', @profile, true)";
        var p = cmd.CreateParameter();
        p.ParameterName = "profile";
        p.Value = actor.ModuleProfileId.ToString();
        cmd.Parameters.Add(p);
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        return actor.ModuleProfileId;
    }
}
