using System.Diagnostics.CodeAnalysis;
using Ledger.Domain.Execution;
using Ledger.Domain.Values;

namespace Ledger.Application.Ports;

/// <summary>
/// The outcome each transaction ID is bound to, for status lookups. It is
/// derived from the input log, so it is only written for durable positions and
/// can always be rebuilt by replay.
/// </summary>
public interface IOutcomeStore
{
    /// <summary>
    /// Records a binding. Keeps the outcome with the highest position, so
    /// recording the same entry again during replay changes nothing.
    /// </summary>
    void Record(TransactionId transactionId, Outcome outcome);

    bool TryGet(TransactionId transactionId, [MaybeNullWhen(false)] out Outcome outcome);
}
