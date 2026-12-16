using Ledger.Domain.Log;

namespace Ledger.Application.Ports;

/// <summary>The durable, hash-chained input log: the source of truth for order.</summary>
public interface IInputLog
{
    /// <summary>
    /// Appends a block of entries. Returns only once every entry is durable, and
    /// throws otherwise. After a throw the log's state is uncertain, so the caller
    /// must stop and recover from what is actually on disk.
    /// </summary>
    void Append(IReadOnlyList<LogEntry> block);

    /// <summary>Durable entries from <paramref name="fromPosition"/> onward, in position order.</summary>
    IEnumerable<LogEntry> ReadFrom(long fromPosition);

    /// <summary>Hash of the chain up to and including <paramref name="position"/>, or null if the log has no such position.</summary>
    string? ChainHashAt(long position);
}
