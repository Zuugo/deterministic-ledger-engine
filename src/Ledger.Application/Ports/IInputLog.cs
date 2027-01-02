using Ledger.Domain.Log;

namespace Ledger.Application.Ports;

/// <summary>The durable, hash-chained input log: the source of truth for order.</summary>
public interface IInputLog
{
    /// <summary>Position of the last durable entry; 0 for an empty log.</summary>
    long LastPosition { get; }

    /// <summary>
    /// Appends a block of entries, all written in <paramref name="term"/>. Terms never go
    /// down along the log; term 0 means written by a single replica, without replication.
    /// Returns only once every entry is durable, and throws otherwise. After a throw the
    /// log's state is uncertain, so the caller must stop and recover from what is
    /// actually on disk.
    /// </summary>
    void Append(long term, IReadOnlyList<LogEntry> block);

    /// <summary>
    /// Removes every entry from <paramref name="fromPosition"/> on; Raft uses this on a
    /// follower whose uncommitted tail differs from the leader's log. The caller must
    /// never cut a committed entry. If it throws, the caller must stop and recover from
    /// what is on disk, which still holds every entry before the cut.
    /// </summary>
    void TruncateFrom(long fromPosition);

    /// <summary>The term of the entry at <paramref name="position"/>; 0 for position 0.</summary>
    long TermAt(long position);

    /// <summary>Durable entries from <paramref name="fromPosition"/> onward, in position order.</summary>
    IEnumerable<LogEntry> ReadFrom(long fromPosition);

    /// <summary>Hash of the chain up to and including <paramref name="position"/>, or null if the log has no such position.</summary>
    string? ChainHashAt(long position);
}
