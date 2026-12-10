using Ledger.Domain.Values;

namespace Ledger.Domain.Log;

/// <summary>
/// A request to move money between two accounts. Business rules (positive
/// amount, sufficient funds) are checked during execution, so an invalid
/// transfer that reaches the log still gets a deterministic rejection.
/// </summary>
public sealed record TransferCommand : Command
{
    public TransactionId TransactionId { get; }

    public AccountId From { get; }

    public AccountId To { get; }

    public Money Amount { get; }

    /// <summary>Unix milliseconds when the client first created the request; retries keep this value.</summary>
    public long CreatedAtMs { get; }

    public TransferCommand(TransactionId transactionId, AccountId from, AccountId to, Money amount, long createdAtMs)
    {
        ArgumentNullException.ThrowIfNull(transactionId);
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(amount);

        TransactionId = transactionId;
        From = from;
        To = to;
        Amount = amount;
        CreatedAtMs = createdAtMs;
    }
}
