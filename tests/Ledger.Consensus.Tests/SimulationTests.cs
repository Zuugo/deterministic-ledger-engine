using Ledger.Simulation;
using Xunit.Abstractions;

namespace Ledger.Consensus.Tests;

/// <summary>
/// Whole-cluster runs under the simulator. Set SIM_SEEDS (and SIM_FIRST_SEED) to run
/// many more seeds, for example overnight.
/// </summary>
public sealed class SimulationTests(ITestOutputHelper output)
{
    private static int SeedCount(int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable("SIM_SEEDS"), out int n) && n > 0 ? n : fallback;

    private static ulong FirstSeed() =>
        ulong.TryParse(Environment.GetEnvironmentVariable("SIM_FIRST_SEED"), out ulong s) ? s : 1;

    [Fact]
    public void ManySeedsKeepRaftSafeAndRecover() => Sweep(SimulationOptions.ForSeed, SeedCount(200));

    [Fact]
    public void StormySeedsKeepRaftSafeAndRecover() => Sweep(SimulationOptions.Stormy, SeedCount(100));

    [Fact]
    public void SameSeedReplaysTheSameRun()
    {
        SimulationResult first = Simulator.Run(42);
        SimulationResult again = Simulator.Run(42);
        SimulationResult other = Simulator.Run(43);

        Assert.Equal(first.TraceHash, again.TraceHash);
        Assert.Equal(first.Stats, again.Stats);
        Assert.NotEqual(first.TraceHash, other.TraceHash);
    }

    [Fact]
    public void CatchesAVoteForACandidateWithAnOutOfDateLog() =>
        AssertCaught(RaftTestFaults.SkipLogUpToDateCheck, SimulationOptions.ForSeed, "is missing committed position");

    [Fact]
    public void CatchesCommittingOldTermEntriesByCountingCopies() =>
        AssertCaught(RaftTestFaults.CommitOldTermEntriesByCount, SimulationOptions.Stormy, "is missing committed position");

    [Fact]
    public void CatchesSendingAVoteBeforeSavingIt() =>
        AssertCaught(RaftTestFaults.ReplyBeforeSavingVote, SimulationOptions.Stormy, "both led term");

    private void Sweep(Func<ulong, SimulationOptions> options, int seeds)
    {
        ulong first = FirstSeed();
        var failures = new List<SimulationResult>();
        long committed = 0;
        long crashes = 0;
        for (ulong seed = first; seed < first + (ulong)seeds; seed++)
        {
            SimulationResult result = new Simulator(options(seed)).Run();
            committed += result.Stats.EntriesCommitted;
            crashes += result.Stats.Crashes;
            if (!result.Passed)
            {
                failures.Add(result);
            }
        }

        output.WriteLine($"{seeds} seeds from {first}: {committed} entries committed, {crashes} crashes, {failures.Count} failed");
        foreach (SimulationResult failure in failures.Take(10))
        {
            output.WriteLine(failure.ToString());
        }

        Assert.Empty(failures);
    }

    /// <summary>Runs seeds with a deliberate bug until one fails for the expected reason.</summary>
    private void AssertCaught(RaftTestFaults bug, Func<ulong, SimulationOptions> options, string expected)
    {
        for (ulong seed = 1; seed <= 300; seed++)
        {
            SimulationResult result = new Simulator(options(seed) with { RaftFaults = bug }).Run();
            if (!result.Passed)
            {
                output.WriteLine($"{bug} caught by seed {seed}: {result.Violations[0]}");
                Assert.Contains(expected, result.Violations[0], StringComparison.Ordinal);
                return;
            }
        }

        Assert.Fail($"{bug} was not caught in 300 seeds.");
    }
}
