using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Ledger.Application.Ports;
using Ledger.Domain.Execution;
using Ledger.Domain.Values;

namespace Ledger.Application.Tests.Fakes;

internal sealed class InMemoryOutcomeStore : IOutcomeStore
{
    private readonly ConcurrentDictionary<TransactionId, Outcome> _outcomes = new();

    /// <summary>When set, each record waits for a release, like a slow database.</summary>
    public SemaphoreSlim? RecordGate { get; set; }

    public void Record(TransactionId transactionId, Outcome outcome)
    {
        RecordGate?.Wait();
        _outcomes.AddOrUpdate(
            transactionId,
            outcome,
            (_, existing) => outcome.Position >= existing.Position ? outcome : existing);
    }

    public bool TryGet(TransactionId transactionId, [MaybeNullWhen(false)] out Outcome outcome) =>
        _outcomes.TryGetValue(transactionId, out outcome);
}
