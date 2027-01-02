using GroupSplit.API.Services;
using GroupSplit.Shared;

namespace GroupSplit.API.Endpoints;

public static class GroupForecastApi
{
    /// <summary>
    /// The group's current month in <c>timeZone</c>: spent so far against a usual month,
    /// repeating expenses still due, and expected balances. See <see cref="IGroupForecastService"/>.
    /// </summary>
    public static RouteHandlerBuilder MapGroupForecast(this RouteGroupBuilder group) =>
        group.MapGet("{id:guid}/forecast", async (Guid id, string timeZone, IGroupForecastService forecasts,
            CancellationToken ct) =>
        {
            if (LocalMonth.Zone(timeZone) is not { } zone)
            {
                return Results.BadRequest("The time zone is not available.");
            }

            return Results.Ok(await forecasts.Forecast(id, zone, ct));
        }).WithName("GetGroupForecast").Produces<GroupForecastResponse>().Produces(StatusCodes.Status400BadRequest);
}
