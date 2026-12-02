using System.Text.Json;
using System.Text.Json.Serialization;
using Andril.API.Authentication;
using Andril.Economy.FlightPoints;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Hobbies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

internal sealed record HobbiesFlightPointsRuntimeOptions(bool Enabled);

/// <summary>
/// Opt-in runtime composition for Hobbies Map Flight Points grant producer, balance, and history.
/// Strictly separate from Learning XP and Economy Coins and exclusively backed by approved Map evidence.
/// </summary>
public static class HobbiesFlightPointsRuntimeExtensions
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ClaimFlightPointsPayload(Guid AttractionId);

    public static IServiceCollection AddVerifiedHobbiesFlightPoints(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Hobbies:Map:FlightPoints:Enabled"))
        {
            return services;
        }

        if (!configuration.GetValue<bool>("Hobbies:Map:Enabled"))
        {
            throw new InvalidOperationException("Hobbies Map Flight Points requires Hobbies:Map:Enabled to be true.");
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new HobbiesFlightPointsRuntimeOptions(true));
        services.TryAddScoped(sp => sp.GetRequiredService<IDbContextFactory<HobbiesMapDbContext>>().CreateDbContext());
        services.TryAddScoped<IFlightPointsLedgerRepository>(sp =>
            new FlightPointsLedgerRepository<HobbiesMapDbContext>(sp.GetRequiredService<HobbiesMapDbContext>()));
        services.TryAddScoped<FlightPointsRewardProducerService>(sp =>
            new FlightPointsRewardProducerService(
                sp.GetRequiredService<IDbContextFactory<HobbiesMapDbContext>>(),
                sp.GetRequiredService<IMapSubmissionTransactionAuthorization>(),
                sp.GetRequiredService<IFlightPointsLedgerRepository>(),
                sp.GetRequiredService<IGalleryActorContext>(),
                sp.GetRequiredService<TimeProvider>()));

        return services;
    }

    public static WebApplication MapVerifiedHobbiesFlightPoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<HobbiesFlightPointsRuntimeOptions>() is null)
        {
            return app;
        }

        var group = app.MapGroup("/api/v1/hobbies/flight-points")
            .RequireAuthorization()
            .WithMetadata(new ConfirmedIdentityRequired())
            .WithTags("Hobbies Flight Points");

        group.MapGet("/balance", (
            HttpContext context,
            IGalleryActorContext actors,
            FlightPointsRewardProducerService producer) =>
            HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors, async (_, ct) =>
                {
                    var net = await producer.ReadBalanceAsync(ct);
                    return net.HasValue
                        ? Results.Ok(new { netBalance = net.Value })
                        : Results.Forbid();
                }))
            .WithName("HobbiesFlightPointsBalanceV1")
            .Produces(200)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapGet("/history", (
            int? offset,
            int? limit,
            HttpContext context,
            IGalleryActorContext actors,
            FlightPointsRewardProducerService producer) =>
        {
            if (offset is < 0 || limit is < 1 or > 100)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Task.FromResult(Results.BadRequest());
            }

            return HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors, async (_, ct) =>
                {
                    var items = await producer.ReadHistoryAsync(offset ?? 0, limit ?? 20, ct);
                    return items is null
                        ? Results.Forbid()
                        : Results.Ok(new { items });
                });
        })
            .WithName("HobbiesFlightPointsHistoryV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        group.MapPost("/contributions/{contributionId:guid}/claim", async (
            Guid contributionId,
            HttpContext context,
            IGalleryActorContext actors,
            FlightPointsRewardProducerService producer) =>
        {
            ClaimFlightPointsPayload? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<ClaimFlightPointsPayload>(context.RequestAborted);
            }
            catch (JsonException)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            if (contributionId == Guid.Empty || body is null || body.AttractionId == Guid.Empty)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            return await HobbiesRuntimeSqlSessionHelper.ExecuteSelfManagedTransactionAsync(
                context, actors, async (_, ct) =>
                {
                    var grant = await producer.ClaimApprovedContributionRewardAsync(
                        body.AttractionId, contributionId, ct);
                    return grant.Outcome switch
                    {
                        FlightPointsGrantOutcome.Granted or FlightPointsGrantOutcome.AlreadyGranted =>
                            Results.Ok(new
                            {
                                outcome = grant.Outcome.ToString(),
                                pointsAwarded = grant.PointsAwarded,
                                includesFirstExplorerBonus = grant.IncludesFirstExplorerBonus,
                                netBalance = grant.NetBalance
                            }),
                        FlightPointsGrantOutcome.Denied or FlightPointsGrantOutcome.Ineligible =>
                            Results.Forbid(),
                        _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable)
                    };
                });
        })
            .WithName("HobbiesFlightPointsClaimV1")
            .Produces(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        return app;
    }
}
