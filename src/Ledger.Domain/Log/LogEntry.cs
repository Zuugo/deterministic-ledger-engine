namespace Ledger.Domain.Log;

/// <summary>
/// One entry in the input log. The sequencer assigns the position (its
/// authoritative order) and the timestamp, which is the only time execution
/// ever sees.
/// </summary>
public sealed record LogEntry
{
    public long Position { get; }

    /// <summary>Unix milliseconds assigned by the sequencer. Never decreases along the log.</summary>
    public long TimestampMs { get; }

    public Command Command { get; }

    public LogEntry(long position, long timestampMs, Command command)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(position, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(timestampMs);
        ArgumentNullException.ThrowIfNull(command);

        Position = position;
        TimestampMs = timestampMs;
        Command = command;
    }
}
