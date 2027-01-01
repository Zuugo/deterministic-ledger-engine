using Ledger.Consensus;

namespace Ledger.Simulation;

/// <summary>One simulated replica: its Raft core while it is up, and its disk, which survives crashes.</summary>
internal sealed class SimReplica(int id, long tickMicroseconds)
{
    public int Id { get; } = id;

    /// <summary>How often this replica's clock ticks; slightly different per replica.</summary>
    public long TickMicroseconds { get; } = tickMicroseconds;

    public bool Up { get; set; }

    /// <summary>Goes up by one at every crash, so ticks from before the crash are ignored.</summary>
    public int Incarnation { get; set; }

    public RaftNode? Raft { get; set; }

    /// <summary>The role from the last RoleChanged action performed.</summary>
    public RaftRole RoleSeen { get; set; }

    // Disk: the vote file, the log, and how far the replica has applied (the outcome store's high-water mark).
    public long Term { get; set; }

    public int? VotedFor { get; set; }

    public List<RaftEntry> Log { get; } = [];

    public long Applied { get; set; }
}
