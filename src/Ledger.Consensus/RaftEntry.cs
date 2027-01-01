namespace Ledger.Consensus;

/// <summary>What a log entry carries.</summary>
public enum RaftEntryKind : byte
{
    /// <summary>A client command. Raft never looks inside the payload.</summary>
    Command = 1,

    /// <summary>
    /// Written by a new leader as soon as it takes over, so entries from earlier
    /// terms can commit without waiting for client traffic. It has no payload.
    /// </summary>
    NewTerm = 2,
}

/// <summary>One entry of the replicated log. The index is the log position.</summary>
public sealed class RaftEntry
{
    public RaftEntry(long index, long term, RaftEntryKind kind, ReadOnlyMemory<byte> payload)
    {
        if (index < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Log positions start at 1.");
        }

        if (term < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(term), term, "Terms start at 1.");
        }

        if (kind is not (RaftEntryKind.Command or RaftEntryKind.NewTerm))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown entry kind.");
        }

        if (kind == RaftEntryKind.NewTerm && !payload.IsEmpty)
        {
            throw new ArgumentException("A new-term entry has no payload.", nameof(payload));
        }

        Index = index;
        Term = term;
        Kind = kind;
        Payload = payload;
    }

    public long Index { get; }

    public long Term { get; }

    public RaftEntryKind Kind { get; }

    public ReadOnlyMemory<byte> Payload { get; }

    public static RaftEntry NewTerm(long index, long term) =>
        new(index, term, RaftEntryKind.NewTerm, ReadOnlyMemory<byte>.Empty);

    public override string ToString() => $"{Index}@{Term} {Kind}";
}
