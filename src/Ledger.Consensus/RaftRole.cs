namespace Ledger.Consensus;

public enum RaftRole
{
    Follower,

    /// <summary>Asking whether the others would vote for it, without raising its term.</summary>
    PreCandidate,

    Candidate,
    Leader,
}
