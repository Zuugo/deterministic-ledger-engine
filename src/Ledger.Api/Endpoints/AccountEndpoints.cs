using System.Security.Claims;
using Ledger.Api.Configuration;
using Ledger.Api.Contracts;
using Ledger.Api.Security;
using Ledger.Application.Engine;
using Ledger.Domain.Values;

namespace Ledger.Api.Endpoints;

public static class AccountEndpoints
{
    public static void MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/accounts/{account}/balances", GetBalances).RequireAuthorization();

        app.MapGet("/health", (LedgerEngine engine) =>
        {
            try
            {
                return engine.Fault is null
                    ? Results.Ok(new { status = "ok", position = engine.Balances.Position })
                    : Results.Json(new { status = "stopped" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (InvalidOperationException)
            {
                return Results.Json(new { status = "starting" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
    }

    /// <summary>Balances as of the last durable position, which the response reports.</summary>
    private static IResult GetBalances(string account, ClaimsPrincipal user, LedgerEngine engine, CurrencyRegistry currencies)
    {
        AccountId id;
        try
        {
            id = new AccountId(account);
        }
        catch (ArgumentException)
        {
            return Results.NotFound();
        }

        if (!Caller.From(user).MayUse(id))
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Not allowed", detail: $"This API key may not view '{id}'.");
        }

        try
        {
            var view = engine.Balances;
            var balances = currencies.All
                .Select(currency => view.BalanceOf(id, currency))
                .Where(balance => !balance.IsZero)
                .OrderBy(balance => balance.Currency.Code, StringComparer.Ordinal)
                .Select(balance => new BalanceResponse(balance.Currency.Code, balance.Minor))
                .ToList();
            return Results.Ok(new BalancesResponse(id.Value, view.Position, balances));
        }
        catch (InvalidOperationException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Ledger unavailable");
        }
    }
}
