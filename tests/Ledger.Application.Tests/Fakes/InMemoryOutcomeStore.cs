using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Ledger.Application.Ports;
using Ledger.Domain.Execution;
using Ledger.Domain.Values;

namespace Ledger.Application.Tests.Fakes;

internal sealed class InMemoryOutcomeStore : IOutcomeStore
{
    private readonly ConcurrentDictionary<TransactionId, Outcome> _outcomes = new();
    private long _recordedThrough;

    /// <summary>When set, each record waits for a release, like a slow database.</summary>
    public SemaphoreSlim? RecordGate { get; set; }

    public long RecordedThrough => Interlocked.Read(ref _recordedThrough);

    public void Record(long throughPosition, IReadOnlyList<OutcomeBinding> bindings)
    {
        RecordGate?.Wait();
        foreach (var binding in bindings)
        {
            _outcomes.AddOrUpdate(
                binding.TransactionId,
                binding.Outcome,
                (_, existing) => binding.Outcome.Position >= existing.Position ? binding.Outcome : existing);
        }

        Interlocked.Exchange(ref _recordedThrough, Math.Max(RecordedThrough, throughPosition));
    }

    public bool TryGet(TransactionId transactionId, [MaybeNullWhen(false)] out Outcome outcome) =>
        _outcomes.TryGetValue(transactionId, out outcome);
}
