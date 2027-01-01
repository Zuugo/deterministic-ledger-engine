namespace Ledger.Consensus;

public sealed record RaftOptions
{
    public required int NodeId { get; init; }

    /// <summary>Every replica in the cluster, including this one.</summary>
    public required IReadOnlyList<int> Members { get; init; }

    /// <summary>
    /// Minimum election timeout. Each wait is chosen at random between this and
    /// twice this, so replicas rarely time out together.
    /// </summary>
    public int ElectionTimeoutTicks { get; init; } = 10;

    public int HeartbeatTicks { get; init; } = 2;

    public int MaxEntriesPerAppend { get; init; } = 1000;

    /// <summary>
    /// How far the leader's log may run ahead of what is committed. Beyond this the
    /// leader turns proposals away until followers catch up.
    /// </summary>
    public int MaxUncommittedEntries { get; init; } = 10_000;

    public bool PreVote { get; init; } = true;

    public bool CheckQuorum { get; init; } = true;

    /// <summary>Deliberate bugs, used only to prove the simulator catches them.</summary>
    internal RaftTestFaults TestFaults { get; init; }

    internal void Validate()
    {
        if (Members is null || Members.Count == 0)
        {
            throw new ArgumentException("The cluster needs at least one member.", nameof(Members));
        }

        if (Members.Distinct().Count() != Members.Count)
        {
            throw new ArgumentException("Member IDs must be distinct.", nameof(Members));
        }

        if (!Members.Contains(NodeId))
        {
            throw new ArgumentException("This replica must be a member.", nameof(NodeId));
        }

        if (HeartbeatTicks < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(HeartbeatTicks), HeartbeatTicks, "Must be at least 1.");
        }

        if (ElectionTimeoutTicks <= HeartbeatTicks)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ElectionTimeoutTicks), ElectionTimeoutTicks, "Must be longer than the heartbeat interval.");
        }

        if (MaxEntriesPerAppend < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxEntriesPerAppend), MaxEntriesPerAppend, "Must be at least 1.");
        }

        if (MaxUncommittedEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxUncommittedEntries), MaxUncommittedEntries, "Must be at least 1.");
        }
    }
}

[Flags]
internal enum RaftTestFaults
{
    None = 0,

    /// <summary>Grant votes without checking that the candidate's log is up to date.</summary>
    SkipLogUpToDateCheck = 1,

    /// <summary>Count copies of entries from earlier terms when committing.</summary>
    CommitOldTermEntriesByCount = 2,

    /// <summary>Send a vote before saving it.</summary>
    ReplyBeforeSavingVote = 4,
}
