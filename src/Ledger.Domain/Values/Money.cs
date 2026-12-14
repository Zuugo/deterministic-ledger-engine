using System.Globalization;

namespace Ledger.Domain.Values;

/// <summary>
/// An amount stored as integer minor units (cents for USD) plus its currency.
/// Each value has exactly one representation, so serialized amounts hash the
/// same everywhere. Arithmetic is overflow-checked and never mixes currencies.
/// </summary>
public sealed record Money : IComparable<Money>
{
    public long Minor { get; }

    public Currency Currency { get; }

    public Money(long minor, Currency currency)
    {
        ArgumentNullException.ThrowIfNull(currency);
        Minor = minor;
        Currency = currency;
    }

    public static Money Zero(Currency currency) => new(0, currency);

    public bool IsZero => Minor == 0;

    public bool IsPositive => Minor > 0;

    public bool IsNegative => Minor < 0;

    public Money Add(Money other)
    {
        EnsureSameCurrency(other);
        return new Money(checked(Minor + other.Minor), Currency);
    }

    public Money Subtract(Money other)
    {
        EnsureSameCurrency(other);
        return new Money(checked(Minor - other.Minor), Currency);
    }

    public Money Negate() => new(checked(-Minor), Currency);

    public int CompareTo(Money? other)
    {
        ArgumentNullException.ThrowIfNull(other);
        EnsureSameCurrency(other);
        return Minor.CompareTo(other.Minor);
    }

    /// <summary>
    /// Converts a major-unit decimal (for example a calculated fee) to minor
    /// units. The rounding mode must come from the active rule set.
    /// </summary>
    public static Money FromDecimal(decimal major, Currency currency, MidpointRounding rounding)
    {
        ArgumentNullException.ThrowIfNull(currency);
        var scaled = decimal.Round(major * ScaleOf(currency), 0, rounding);
        return new Money(decimal.ToInt64(scaled), currency);
    }

    /// <summary>Major-unit value for calculations. Never use it for storage or hashing.</summary>
    public decimal ToDecimal() => Minor / ScaleOf(Currency);

    public static Money operator +(Money left, Money right) => left.Add(right);

    public static Money operator -(Money left, Money right) => left.Subtract(right);

    public static Money operator -(Money value) => value.Negate();

    public static bool operator <(Money left, Money right) => left.CompareTo(right) < 0;

    public static bool operator >(Money left, Money right) => left.CompareTo(right) > 0;

    public static bool operator <=(Money left, Money right) => left.CompareTo(right) <= 0;

    public static bool operator >=(Money left, Money right) => left.CompareTo(right) >= 0;

    /// <summary>Display only, for example "50.00 USD".</summary>
    public override string ToString() =>
        ToDecimal().ToString("F" + Currency.MinorUnits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
        + " " + Currency.Code;

    private void EnsureSameCurrency(Money other)
    {
        if (other.Currency != Currency)
        {
            throw new InvalidOperationException($"Cannot combine {Currency.Code} with {other.Currency.Code}.");
        }
    }

    private static decimal ScaleOf(Currency currency)
    {
        decimal scale = 1m;
        for (var i = 0; i < currency.MinorUnits; i++)
        {
            scale *= 10m;
        }

        return scale;
    }
}
