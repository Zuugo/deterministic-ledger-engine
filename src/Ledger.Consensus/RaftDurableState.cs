namespace Ledger.Consensus;

/// <summary>
/// What a replica has on disk when it starts: the vote file, its log, and the last
/// position it knows was committed (for example the outcome store's high-water mark).
/// </summary>
public sealed record RaftDurableState(
    long Term,
    int? VotedFor,
    IReadOnlyList<RaftEntry> Log,
    long KnownCommitted)
{
    public static RaftDurableState Empty { get; } = new(0, null, [], 0);
}
