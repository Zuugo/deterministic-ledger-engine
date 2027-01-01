namespace Ledger.Consensus;

/// <summary>A message between replicas. Term is the sender's current term unless noted.</summary>
public abstract record RaftMessage(int From, int To, long Term);

/// <summary>
/// "Would you vote for me?" Term is the term the sender would stand in (its own
/// term + 1). Receiving it never changes anyone's term.
/// </summary>
public sealed record PreVoteRequest(int From, int To, long Term, long LastIndex, long LastTerm)
    : RaftMessage(From, To, Term);

/// <summary>A yes carries the term that was asked about; a no carries the responder's term.</summary>
public sealed record PreVoteResponse(int From, int To, long Term, bool Granted)
    : RaftMessage(From, To, Term);

public sealed record VoteRequest(int From, int To, long Term, long LastIndex, long LastTerm)
    : RaftMessage(From, To, Term);

public sealed record VoteResponse(int From, int To, long Term, bool Granted)
    : RaftMessage(From, To, Term);

/// <summary>
/// Entries to append after PrevIndex, which must hold PrevTerm. With no entries it
/// is a heartbeat.
/// </summary>
public sealed record AppendRequest(
    int From,
    int To,
    long Term,
    long PrevIndex,
    long PrevTerm,
    IReadOnlyList<RaftEntry> Entries,
    long LeaderCommit)
    : RaftMessage(From, To, Term);

/// <summary>
/// On success, Index is the last position known to match the leader. On failure it
/// is a hint: the follower's log is known to match up to at most Index.
/// </summary>
public sealed record AppendResponse(int From, int To, long Term, bool Success, long Index)
    : RaftMessage(From, To, Term);
