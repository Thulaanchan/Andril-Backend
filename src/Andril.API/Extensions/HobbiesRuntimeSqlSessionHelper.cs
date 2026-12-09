using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using Andril.API.Authorization.Hobbies;
using Andril.Hobbies.Interfaces;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Andril.API.Extensions;

internal sealed class HobbiesRequestActorState : IGalleryActorContext
{
    public GalleryActor? Current { get; private set; }

    internal void Bind(GalleryActor? actor) => Current = actor;
}

internal sealed class HobbiesRlsTransactionInterceptor<TDbContext>(
    IHttpContextAccessor httpContextAccessor,
    string runtimeRole) : DbTransactionInterceptor
    where TDbContext : DbContext
{
    public override async ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        var (profileId, subjectId) = TryGetBoundScope();
        if (profileId.HasValue)
        {
            await HobbiesRuntimeSqlSessionHelper.ApplyRoleAndProfileAsync(
                connection, result, runtimeRole, profileId.Value, subjectId, cancellationToken);
        }

        return await base.TransactionStartedAsync(connection, eventData, result, cancellationToken);
    }

    public override DbTransaction TransactionStarted(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result)
    {
        var (profileId, subjectId) = TryGetBoundScope();
        if (profileId.HasValue)
        {
            HobbiesRuntimeSqlSessionHelper.ApplyRoleAndProfileAsync(
                connection, result, runtimeRole, profileId.Value, subjectId, CancellationToken.None)
                .GetAwaiter().GetResult();
        }

        return base.TransactionStarted(connection, eventData, result);
    }

    private (Guid? ProfileId, Guid? SubjectId) TryGetBoundScope()
    {
        var items = httpContextAccessor.HttpContext?.Items;
        if (items is not null && items.TryGetValue(HobbiesRuntimeSqlSessionHelper.BoundProfileItemKey, out var value)
            && value is Guid profileId && profileId != Guid.Empty)
        {
            var subject = items.TryGetValue(HobbiesRuntimeSqlSessionHelper.BoundSubjectItemKey, out var sVal)
                && sVal is Guid sid && sid != Guid.Empty
                ? sid : (Guid?)null;
            return (profileId, subject);
        }

        return (null, null);
    }
}

internal static partial class HobbiesRuntimeSqlSessionHelper
{
    internal static readonly object BoundProfileItemKey = new();
    internal static readonly object BoundSubjectItemKey = new();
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
        GalleryActor? actor;
        if (actorContext is HobbiesRequestActorState state)
        {
            if (context.RequestServices.GetService<ICurrentUser>() is null)
            {
                state.Bind(null);
                actor = null;
            }
            else
            {
                var resolver = context.RequestServices.GetService<AccountBackedGalleryActorResolver>();
                actor = resolver is null ? null : await resolver.ResolveAsync(cancellationToken);
                state.Bind(actor);
            }
        }
        else
        {
            actor = actorContext.Current;
        }

        if (actor is { IsActive: true, Module: "Hobbies" } && actor.ModuleProfileId != Guid.Empty)
        {
            context.Items[BoundProfileItemKey] = actor.ModuleProfileId;
            var currentUser = context.RequestServices.GetService<ICurrentUser>();
            if (currentUser is { IsAuthenticated: true, UserId: Guid subjectId } && subjectId != Guid.Empty)
            {
                context.Items[BoundSubjectItemKey] = subjectId;
            }
            else
            {
                context.Items.Remove(BoundSubjectItemKey);
            }
        }
        else
        {
            context.Items.Remove(BoundProfileItemKey);
            context.Items.Remove(BoundSubjectItemKey);
        }

        return actor;
    }

    internal static async Task ApplyRoleAndProfileAsync(
        DbConnection connection,
        DbTransaction transaction,
        string runtimeRole,
        Guid profileId,
        Guid? subjectId,
        CancellationToken ct)
    {
        if (!SafeIdentifierPattern().IsMatch(runtimeRole))
        {
            throw new InvalidOperationException("Hobbies runtime role is invalid.");
        }

        await using (var checkCmd = connection.CreateCommand())
        {
            checkCmd.Transaction = transaction;
            checkCmd.CommandText = "SELECT current_user = $1 AND EXISTS(SELECT 1 FROM pg_roles WHERE rolname = $1 AND NOT rolsuper AND NOT rolbypassrls), EXISTS(SELECT 1 FROM pg_roles WHERE rolname = $1 AND NOT rolsuper AND NOT rolbypassrls)";
            var p = checkCmd.CreateParameter();
            p.Value = runtimeRole;
            checkCmd.Parameters.Add(p);
            await using var reader = await checkCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || !reader.GetBoolean(1))
            {
                throw new InvalidOperationException("Hobbies runtime role is missing or too privileged.");
            }

            if (!reader.GetBoolean(0))
            {
                await reader.CloseAsync();
                await using var roleCmd = connection.CreateCommand();
                roleCmd.Transaction = transaction;
                roleCmd.CommandText = "SET LOCAL ROLE \"" + runtimeRole + "\"";
                await roleCmd.ExecuteNonQueryAsync(ct);
            }
        }

        await using var gucCmd = connection.CreateCommand();
        gucCmd.Transaction = transaction;
        if (subjectId is Guid subject && subject != Guid.Empty)
        {
            gucCmd.CommandText = "SELECT set_config('andril.hobbies_profile', $1, true), set_config('andril.subject', $2, true)";
            var gucParam = gucCmd.CreateParameter();
            gucParam.Value = profileId.ToString();
            gucCmd.Parameters.Add(gucParam);
            var subjParam = gucCmd.CreateParameter();
            subjParam.Value = subject.ToString();
            gucCmd.Parameters.Add(subjParam);
        }
        else
        {
            gucCmd.CommandText = "SELECT set_config('andril.hobbies_profile', $1, true)";
            var gucParam = gucCmd.CreateParameter();
            gucParam.Value = profileId.ToString();
            gucCmd.Parameters.Add(gucParam);
        }
        await gucCmd.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<IResult> ExecuteAuthorizedAsync<TDbContext>(
        HttpContext context,
        TDbContext db,
        IGalleryActorContext actorContext,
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

    internal static async Task<IResult> ExecuteSelfManagedTransactionAsync(
        HttpContext context,
        IGalleryActorContext actorContext,
        Func<Guid, CancellationToken, Task<IResult>> action)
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

        try
        {
            return await action(actor.ModuleProfileId, ct);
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
