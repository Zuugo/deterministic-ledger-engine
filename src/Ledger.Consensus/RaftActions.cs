namespace Ledger.Consensus;

/// <summary>
/// Something the replica's driver must do. Actions are performed in order, and a
/// save (<see cref="SaveVote"/>, <see cref="WriteLog"/>) must be durable before any
/// later action is performed.
/// </summary>
public abstract record RaftAction;

/// <summary>Save the current term and vote to the vote file.</summary>
public sealed record SaveVote(long Term, int? VotedFor) : RaftAction;

/// <summary>
/// Change the log: if TruncateFrom is set, first remove every entry from that
/// position on, then append Entries.
/// </summary>
public sealed record WriteLog(long? TruncateFrom, IReadOnlyList<RaftEntry> Entries) : RaftAction;

public sealed record SendMessage(RaftMessage Message) : RaftAction;

/// <summary>Entries up to and including Index are committed and may be executed.</summary>
public sealed record Commit(long Index) : RaftAction;

/// <summary>The replica's role, term or known leader changed.</summary>
public sealed record RoleChanged(RaftRole Role, long Term, int? LeaderId) : RaftAction;
