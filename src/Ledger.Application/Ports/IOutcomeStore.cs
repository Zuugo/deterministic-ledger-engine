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
    /// <summary>The highest log position whose bindings have been recorded; 0 if none.</summary>
    long RecordedThrough { get; }

    /// <summary>
    /// Records the bindings for every position up to <paramref name="throughPosition"/> in one
    /// write, and raises <see cref="RecordedThrough"/> to it. For each ID it keeps the outcome with
    /// the highest position, so recording the same entries again during replay changes nothing.
    /// </summary>
    void Record(long throughPosition, IReadOnlyList<OutcomeBinding> bindings);

    bool TryGet(TransactionId transactionId, [MaybeNullWhen(false)] out Outcome outcome);
}

/// <summary>A transaction ID and the outcome it is bound to.</summary>
public sealed record OutcomeBinding(TransactionId TransactionId, Outcome Outcome);
