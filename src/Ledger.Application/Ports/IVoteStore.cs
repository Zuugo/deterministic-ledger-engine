namespace Ledger.Application.Ports;

/// <summary>A replica's current term and whom it voted for in that term, if anyone.</summary>
public sealed record SavedVote(long Term, int? VotedFor)
{
    /// <summary>What a replica that has never saved a vote starts with.</summary>
    public static SavedVote None { get; } = new(0, null);
}

/// <summary>
/// Where a replica keeps its term and vote. The vote is saved before it is sent, so a
/// replica never votes twice in one term, even across a crash.
/// </summary>
public interface IVoteStore
{
    /// <summary>The saved term and vote; <see cref="SavedVote.None"/> if none was ever saved.</summary>
    SavedVote Load();

    /// <summary>
    /// Saves durably, or throws. After a throw what is on disk is uncertain, so the
    /// replica must stop and restart from what is actually saved.
    /// </summary>
    void Save(SavedVote vote);
}
