using System.Diagnostics.CodeAnalysis;
using Ledger.Domain.Values;

namespace Ledger.Api.Configuration;

/// <summary>The currencies the API accepts. Clients send only the code; the server decides the decimal places.</summary>
public sealed class CurrencyRegistry
{
    private readonly Dictionary<string, Currency> _currencies;

    public CurrencyRegistry(IReadOnlyDictionary<string, int> minorUnitsByCode)
    {
        ArgumentNullException.ThrowIfNull(minorUnitsByCode);
        _currencies = minorUnitsByCode.ToDictionary(c => c.Key, c => new Currency(c.Key, c.Value), StringComparer.Ordinal);
    }

    public IEnumerable<Currency> All => _currencies.Values;

    public bool TryGet(string? code, [MaybeNullWhen(false)] out Currency currency)
    {
        currency = null;
        return code is not null && _currencies.TryGetValue(code, out currency);
    }
}
