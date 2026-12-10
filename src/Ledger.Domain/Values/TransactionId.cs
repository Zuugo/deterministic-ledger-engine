namespace Ledger.Domain.Values;

/// <summary>Client-supplied identity of a transaction, used for duplicate detection.</summary>
public sealed record TransactionId : IComparable<TransactionId>
{
    public const int MaxLength = 128;

    public string Value { get; }

    public TransactionId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxLength)
        {
            throw new ArgumentException($"Transaction ID must be 1 to {MaxLength} non-blank characters.", nameof(value));
        }

        Value = value;
    }

    public int CompareTo(TransactionId? other) => string.CompareOrdinal(Value, other?.Value);

    public override string ToString() => Value;
}
