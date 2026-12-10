namespace Ledger.Domain.Values;

/// <summary>Identifies an account. Compared and sorted ordinally, never by culture.</summary>
public sealed record AccountId : IComparable<AccountId>
{
    public const int MaxLength = 128;

    /// <summary>
    /// The account money enters and leaves through. Under rule set v1 it is the
    /// only account allowed to go negative, which keeps all balances summing to zero.
    /// </summary>
    public static readonly AccountId World = new("@world");

    public string Value { get; }

    public AccountId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxLength)
        {
            throw new ArgumentException($"Account ID must be 1 to {MaxLength} non-blank characters.", nameof(value));
        }

        Value = value;
    }

    public int CompareTo(AccountId? other) => string.CompareOrdinal(Value, other?.Value);

    public override string ToString() => Value;
}
