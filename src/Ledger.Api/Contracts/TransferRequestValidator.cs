using Ledger.Api.Configuration;
using Ledger.Domain.Log;
using Ledger.Domain.Values;

namespace Ledger.Api.Contracts;

/// <summary>
/// The checks at the door: only things the request itself can show. Business
/// rules such as "is there enough money?" are left to the executor, which
/// knows the balance at the request's exact position in the log.
/// </summary>
public static class TransferRequestValidator
{
    /// <summary>The largest whole number JavaScript can hold exactly (2^53 − 1), so no client ever sees a rounded amount.</summary>
    public const long MaxAmountMinor = 9_007_199_254_740_991;

    public static bool TryCreate(
        TransferRequest request,
        CurrencyRegistry currencies,
        out TransferCommand? command,
        out Dictionary<string, string[]> errors)
    {
        errors = [];
        command = null;

        var transactionId = Parse(request.TransactionId, "transactionId", value => new TransactionId(value), errors);
        var from = Parse(request.From, "from", value => new AccountId(value), errors);
        var to = Parse(request.To, "to", value => new AccountId(value), errors);

        if (from is not null && from == to)
        {
            errors["to"] = ["Must be a different account from 'from'."];
        }

        if (!currencies.TryGet(request.Currency, out var currency))
        {
            errors["currency"] = [request.Currency is null ? "Required." : $"'{request.Currency}' is not a supported currency."];
        }

        if (request.AmountMinor is not { } amount)
        {
            errors["amountMinor"] = ["Required."];
        }
        else if (amount is < 1 or > MaxAmountMinor)
        {
            errors["amountMinor"] = [$"Must be a whole number of minor units from 1 to {MaxAmountMinor}."];
        }

        if (request.CreatedAtMs is not > 0)
        {
            errors["createdAtMs"] = ["Required: when the request was first created, in Unix milliseconds."];
        }

        if (errors.Count > 0)
        {
            return false;
        }

        command = new TransferCommand(transactionId!, from!, to!, new Money(request.AmountMinor!.Value, currency!), request.CreatedAtMs!.Value);
        return true;
    }

    private static T? Parse<T>(string? value, string field, Func<string, T> create, Dictionary<string, string[]> errors)
        where T : class
    {
        if (value is null)
        {
            errors[field] = ["Required."];
            return null;
        }

        try
        {
            return create(value);
        }
        catch (ArgumentException exception)
        {
            errors[field] = [exception.Message.Split(" (Parameter", 2)[0]];
            return null;
        }
    }
}
