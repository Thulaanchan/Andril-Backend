using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using Andril.API.Authorization.Hobbies;
using Andril.Hobbies.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Andril.API.Extensions;

internal sealed class HobbiesRequestActorState : IGalleryActorContext
{
    public GalleryActor? Current { get; private set; }

    internal void Bind(GalleryActor? actor) => Current = actor;
}

internal static partial class HobbiesRuntimeSqlSessionHelper
{
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifierPattern();

    internal static string ValidateRuntimeRole(string? role, string featureName)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            throw new InvalidOperationException($"{featureName} requires a configured restricted PostgreSQL RuntimeRole.");
        }

        var trimmed = role.Trim();
        if (!SafeIdentifierPattern().IsMatch(trimmed))
        {
            throw new InvalidOperationException($"{featureName} RuntimeRole '{trimmed}' is not a valid PostgreSQL identifier.");
        }

        return trimmed;
    }

    internal static string ResolveConnectionString(IConfiguration configuration, string featureSection, string connectionKey)
    {
        var candidate = configuration[$"{featureSection}:ConnectionString"];
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = configuration.GetConnectionString(connectionKey);
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = configuration["Database:ConnectionString"];
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = configuration.GetConnectionString("DefaultConnection");

        if (string.IsNullOrWhiteSpace(candidate))
        {
            throw new InvalidOperationException($"{featureSection} requires a configured PostgreSQL connection string.");
        }

        var builder = new NpgsqlConnectionStringBuilder(candidate)
        {
            Enlist = false,
            NoResetOnClose = false
        };
        return builder.ConnectionString;
    }

    internal static async Task<GalleryActor?> ResolveAndBindActorAsync(
        HttpContext context,
        IGalleryActorContext actorContext,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (actorContext is HobbiesRequestActorState state)
        {
            var resolver = context.RequestServices.GetService<AccountBackedGalleryActorResolver>();
            var resolved = resolver is null ? null : await resolver.ResolveAsync(cancellationToken);
            state.Bind(resolved);
            return resolved;
        }

        return actorContext.Current;
    }

    internal static async Task<IResult> ExecuteAuthorizedAsync<TDbContext>(
        HttpContext context,
        TDbContext db,
        IGalleryActorContext actorContext,
        string runtimeRole,
        bool commitTransaction,
        Func<Guid, CancellationToken, Task<IResult>> action)
        where TDbContext : DbContext
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        var ct = context.RequestAborted;
        ct.ThrowIfCancellationRequested();

        var actor = await ResolveAndBindActorAsync(context, actorContext, ct);
        if (actor is not { IsActive: true, Module: "Hobbies" } || actor.ModuleProfileId == Guid.Empty)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Hobbies profile access denied.");
        }

        if (db.Database.CurrentTransaction is not null
            || db.Database.GetDbConnection().State != ConnectionState.Closed)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Hobbies persistence connection unavailable.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            var isRestricted = await db.Database.SqlQuery<bool>(
                $"SELECT EXISTS(SELECT 1 FROM pg_roles WHERE rolname = {runtimeRole} AND NOT rolsuper AND NOT rolbypassrls) AS \"Value\"")
                .SingleAsync(ct);
            if (!isRestricted)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Hobbies runtime role is not safe or missing.");
            }

            var currentRole = await db.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync(ct);
            if (!string.Equals(currentRole, runtimeRole, StringComparison.Ordinal))
            {
                if (!SafeIdentifierPattern().IsMatch(runtimeRole))
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Hobbies runtime role invalid.");
                await using DbCommand roleCmd = db.Database.GetDbConnection().CreateCommand();
                roleCmd.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
                roleCmd.CommandText = "SET LOCAL ROLE \"" + runtimeRole + "\"";
                await roleCmd.ExecuteNonQueryAsync(ct);
            }

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT set_config('andril.hobbies_profile', {actor.ModuleProfileId.ToString()}, true)", ct);

            var result = await action(actor.ModuleProfileId, ct);
            if (commitTransaction)
            {
                await tx.CommitAsync(ct);
            }
            else
            {
                await tx.RollbackAsync(ct);
            }

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Hobbies runtime operation is unavailable.");
        }
    }
}
