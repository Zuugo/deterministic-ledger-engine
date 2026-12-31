using Ledger.Consensus;

namespace Ledger.Simulation;

/// <summary>
/// Everything that shapes one simulated run. Every choice the simulator makes comes
/// from <see cref="Seed"/>, so the same options always give the same run.
/// </summary>
public sealed record SimulationOptions
{
    public required ulong Seed { get; init; }

    public int Replicas { get; init; } = 3;

    /// <summary>How long faults are injected.</summary>
    public long FaultMs { get; init; } = 30_000;

    /// <summary>How long the cluster runs fault-free afterwards, to show it recovers.</summary>
    public long SettleMs { get; init; } = 15_000;

    /// <summary>
    /// How long clients keep writing after the faults stop. The rest of the settle
    /// time is quiet, so every replica can catch up.
    /// </summary>
    public long ProposalsAfterFaultsMs { get; init; } = 2_000;

    public int TickMs { get; init; } = 10;

    /// <summary>Each replica's clock runs up to this much fast or slow (0.05 = 5%).</summary>
    public double MaxClockDrift { get; init; } = 0.05;

    public int MinLatencyMs { get; init; } = 1;

    public int MaxLatencyMs { get; init; } = 30;

    public double DropRate { get; init; } = 0.05;

    public double DuplicateRate { get; init; } = 0.02;

    public double CrashesPerSecond { get; init; } = 0.2;

    /// <summary>Chance that a save is interrupted by a crash part-way.</summary>
    public double CrashDuringWriteRate { get; init; } = 0.01;

    public int MinDownMs { get; init; } = 50;

    public int MaxDownMs { get; init; } = 3_000;

    public double PartitionsPerSecond { get; init; } = 0.2;

    public int MinPartitionMs { get; init; } = 100;

    public int MaxPartitionMs { get; init; } = 5_000;

    /// <summary>Average time between client proposals.</summary>
    public int ProposalEveryMs { get; init; } = 20;

    public int ElectionTimeoutTicks { get; init; } = 15;

    public int HeartbeatTicks { get; init; } = 3;

    public int MaxEntriesPerAppend { get; init; } = 64;

    public int MaxUncommittedEntries { get; init; } = 2_048;

    /// <summary>Deliberate Raft bugs, to prove the checks catch them.</summary>
    internal RaftTestFaults RaftFaults { get; init; }

    /// <summary>
    /// Options whose fault rates are themselves chosen by the seed, so a sweep over
    /// many seeds explores calm runs, stormy runs and everything between.
    /// </summary>
    public static SimulationOptions ForSeed(ulong seed)
    {
        var r = new DeterministicRandom(seed ^ 0x5DEECE66DUL);
        int batch = 1 + r.Next(100);
        int maxLatency = 2 + r.Next(99);
        return new SimulationOptions
        {
            Seed = seed,
            MaxClockDrift = r.NextDouble() * 0.1,
            MaxLatencyMs = maxLatency,
            DropRate = r.NextDouble() * 0.2,
            DuplicateRate = r.NextDouble() * 0.1,
            CrashesPerSecond = r.NextDouble() * 0.5,
            CrashDuringWriteRate = r.NextDouble() * 0.05,
            PartitionsPerSecond = r.NextDouble() * 0.5,
            ProposalEveryMs = 5 + r.Next(96),
            MaxEntriesPerAppend = batch,
            MaxUncommittedEntries = batch * 32,
            ElectionTimeoutTicks = ElectionTimeoutFor(maxLatency, minimumTicks: 15),
        };
    }

    /// <summary>
    /// Far harsher than <see cref="ForSeed"/>: two crashes a second, many of them in
    /// the middle of a save, restarts within milliseconds, a network cut every second,
    /// tiny batches and short election timeouts. Rare orders of events, such as a
    /// crash between sending a vote and saving it, turn up much more often.
    /// </summary>
    public static SimulationOptions Stormy(ulong seed)
    {
        SimulationOptions o = ForSeed(seed);
        int batch = 1 + (int)(seed % 3);
        return o with
        {
            CrashesPerSecond = 2,
            CrashDuringWriteRate = 0.3,
            MinDownMs = 1,
            MaxDownMs = 40,
            PartitionsPerSecond = 1,
            MaxEntriesPerAppend = batch,
            MaxUncommittedEntries = 32 * batch,
            HeartbeatTicks = 2,
            ElectionTimeoutTicks = ElectionTimeoutFor(o.MaxLatencyMs, minimumTicks: 5),
        };
    }

    /// <summary>
    /// Raft only elects a leader when a round trip fits well inside the election
    /// timeout, so the shortest timeout is kept at one and a half times the longest
    /// round trip (three one-way delays).
    /// </summary>
    private static int ElectionTimeoutFor(int maxLatencyMs, int minimumTicks)
    {
        const int TickMs = 10;
        return Math.Max(minimumTicks, ((3 * maxLatencyMs) + TickMs - 1) / TickMs);
    }
}
