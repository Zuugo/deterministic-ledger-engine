namespace Ledger.Simulation;

public sealed record SimulationStats(
    long Events,
    long MessagesSent,
    long MessagesDropped,
    long Crashes,
    long CrashesDuringWrites,
    long Partitions,
    long LeadersElected,
    long HighestTerm,
    long EntriesAccepted,
    long EntriesTurnedAway,
    long EntriesCommitted);

public sealed record SimulationResult(
    ulong Seed,
    IReadOnlyList<string> Violations,
    SimulationStats Stats,
    ulong TraceHash)
{
    public bool Passed => Violations.Count == 0;

    public override string ToString() =>
        $"seed {Seed}: {(Passed ? "passed" : "FAILED: " + string.Join("; ", Violations))} ({Stats})";
}
