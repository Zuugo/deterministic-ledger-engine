using System.Diagnostics.CodeAnalysis;
using Ledger.Domain.Log;
using Ledger.Domain.Values;

namespace Ledger.Domain.Execution;

/// <summary>
/// The transaction IDs the executor still remembers. An ID is kept until its
/// request's creation time plus the window falls behind the log timestamp.
/// Anything created before the window is rejected as expired, so every copy of
/// a transaction is either remembered or rejected.
/// </summary>
public sealed class IdWindow
{
    private readonly Dictionary<TransactionId, Entry> _entries = [];
    private readonly SortedSet<ExpiryKey> _byExpiry = new(ExpiryKeyComparer.Instance);

    /// <summary>A remembered transaction and the outcome its ID is bound to.</summary>
    public sealed record Entry(TransferCommand Command, Outcome Outcome, long ExpiresAtMs);

    public int Count => _entries.Count;

    public bool TryGet(TransactionId transactionId, [MaybeNullWhen(false)] out Entry entry) =>
        _entries.TryGetValue(transactionId, out entry);

    /// <summary>Remembered entries in canonical (ordinal ID) order, for snapshots.</summary>
    public IReadOnlyList<Entry> Entries() =>
        [.. _entries.Values.OrderBy(e => e.Command.TransactionId)];

    internal void Remember(TransferCommand command, Outcome outcome, long expiresAtMs)
    {
        _entries.Add(command.TransactionId, new Entry(command, outcome, expiresAtMs));
        _byExpiry.Add(new ExpiryKey(expiresAtMs, command.TransactionId));
    }

    /// <summary>Forgets every ID whose window ended before <paramref name="logTimestampMs"/>. Safe to repeat.</summary>
    internal void Prune(long logTimestampMs)
    {
        while (_byExpiry.Count > 0 && _byExpiry.Min.ExpiresAtMs < logTimestampMs)
        {
            var oldest = _byExpiry.Min;
            _byExpiry.Remove(oldest);
            _entries.Remove(oldest.TransactionId);
        }
    }

    private readonly record struct ExpiryKey(long ExpiresAtMs, TransactionId TransactionId);

    private sealed class ExpiryKeyComparer : IComparer<ExpiryKey>
    {
        public static readonly ExpiryKeyComparer Instance = new();

        public int Compare(ExpiryKey x, ExpiryKey y)
        {
            var byTime = x.ExpiresAtMs.CompareTo(y.ExpiresAtMs);
            return byTime != 0 ? byTime : x.TransactionId.CompareTo(y.TransactionId);
        }
    }
}
