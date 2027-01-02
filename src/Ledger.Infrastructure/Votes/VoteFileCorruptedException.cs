namespace Ledger.Infrastructure.Votes;

/// <summary>
/// The vote file cannot be trusted. The replica must not start: guessing "no vote"
/// could let it vote twice in one term.
/// </summary>
public sealed class VoteFileCorruptedException(string message) : Exception(message);
