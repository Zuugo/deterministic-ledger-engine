namespace Ledger.Application.Engine;

public sealed record EngineOptions
{
    /// <summary>How long a submit waits for its outcome before answering Accepted or Pending.</summary>
    public TimeSpan ReplyTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Most entries in one block, which is written with one fsync.</summary>
    public int MaxBlockSize { get; init; } = 1_000;

    /// <summary>A snapshot is captured after every position divisible by this.</summary>
    public long SnapshotInterval { get; init; } = 100_000;

    /// <summary>Requests that can wait for the sequencer before submitters have to wait for space.</summary>
    public int QueueCapacity { get; init; } = 10_000;
}
