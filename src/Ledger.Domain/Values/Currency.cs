namespace Ledger.Domain.Values;

/// <summary>
/// A currency and the number of decimal places its minor unit uses
/// (USD 2, JPY 0, KWD 3).
/// </summary>
public sealed record Currency
{
    public string Code { get; }

    public int MinorUnits { get; }

    public Currency(string code, int minorUnits)
    {
        if (code is null || code.Length != 3 || !code.All(c => c is >= 'A' and <= 'Z'))
        {
            throw new ArgumentException("Currency code must be three uppercase letters.", nameof(code));
        }

        if (minorUnits is < 0 or > 4)
        {
            throw new ArgumentOutOfRangeException(nameof(minorUnits), "Minor units must be between 0 and 4.");
        }

        Code = code;
        MinorUnits = minorUnits;
    }

    public override string ToString() => Code;
}
