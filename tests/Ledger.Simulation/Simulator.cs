using Ledger.Consensus;

namespace Ledger.Simulation;

/// <summary>
/// Runs a whole cluster on one thread. The seed decides every message delay, loss
/// and duplicate, every crash and network cut, every clock speed and every client
/// request, so the same seed always replays the same run. Raft's safety rules are
/// checked as the run goes; after the faults stop, the cluster must recover.
/// </summary>
public sealed class Simulator
{
    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    private readonly SimulationOptions _options;
    private readonly DeterministicRandom _random;
    private readonly PriorityQueue<SimEvent, (long Time, long Sequence)> _queue = new();
    private readonly SimReplica[] _replicas;
    private readonly int[] _memberIds;
    private readonly bool[,] _linkDown;
    private readonly List<(long Term, ulong Hash)> _applied = [];
    private readonly Dictionary<long, int> _leaderOfTerm = [];
    private readonly List<string> _violations = [];

    private long _now;
    private long _sequence;
    private ulong _trace = FnvOffset;
    private bool _faultsOn = true;
    private bool _proposalsOn = true;
    private long _partitionId;
    private long _appliedWhenFaultsEnded;

    private long _events;
    private long _sent;
    private long _dropped;
    private long _crashes;
    private long _crashesDuringWrites;
    private long _partitions;
    private long _leadersElected;
    private long _highestTerm;
    private long _proposed;
    private long _turnedAway;

    private readonly Action<string>? _log;

    /// <param name="options">The run to simulate.</param>
    /// <param name="log">If given, receives a line for every event, to study a failing seed.</param>
    public Simulator(SimulationOptions options, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Validate(options);
        _options = options;
        _log = log;
        _random = new DeterministicRandom(options.Seed);
        _memberIds = Enumerable.Range(1, options.Replicas).ToArray();
        _linkDown = new bool[options.Replicas, options.Replicas];
        _replicas = new SimReplica[options.Replicas];
        for (int i = 0; i < options.Replicas; i++)
        {
            double drift = ((_random.NextDouble() * 2) - 1) * options.MaxClockDrift;
            long tick = Math.Max(1, (long)Math.Round(options.TickMs * 1000.0 * (1 + drift)));
            _replicas[i] = new SimReplica(i + 1, tick);
        }
    }

    /// <summary>Runs one seed with fault rates chosen by the seed itself.</summary>
    public static SimulationResult Run(ulong seed) => new Simulator(SimulationOptions.ForSeed(seed)).Run();

    public SimulationResult Run()
    {
        foreach (SimReplica replica in _replicas)
        {
            Start(replica);
        }

        ScheduleNextCrash();
        ScheduleNextPartition();
        Schedule(_now + Ms(1 + _random.Next(_options.ProposalEveryMs * 2)), new ProposeEvent());
        Schedule(Ms(_options.FaultMs), new EndFaultsEvent());
        Schedule(Ms(_options.FaultMs + _options.ProposalsAfterFaultsMs), new StopProposalsEvent());
        long end = Ms(_options.FaultMs + _options.SettleMs);

        while (_violations.Count == 0 && _queue.TryDequeue(out SimEvent? next, out var when))
        {
            if (when.Time > end)
            {
                break;
            }

            _now = when.Time;
            _events++;
            Mix(_now);
            Process(next);
        }

        if (_violations.Count == 0)
        {
            FinalChecks();
        }

        if (_log is not null)
        {
            LogFinalState();
        }

        Mix(_applied.Count);
        return new SimulationResult(
            _options.Seed,
            [.. _violations],
            new SimulationStats(
                _events,
                _sent,
                _dropped,
                _crashes,
                _crashesDuringWrites,
                _partitions,
                _leadersElected,
                _highestTerm,
                _proposed,
                _turnedAway,
                _applied.Count),
            _trace);
    }

    private void Process(SimEvent next)
    {
        switch (next)
        {
            case TickEvent tick:
                OnTick(tick);
                break;
            case DeliverEvent delivery:
                OnDeliver(delivery.Message);
                break;
            case CrashEvent:
                OnCrashEvent();
                break;
            case RestartEvent restart:
                OnRestart(restart.Replica);
                break;
            case PartitionEvent:
                OnPartitionEvent();
                break;
            case HealEvent heal:
                if (heal.PartitionId == _partitionId)
                {
                    HealNetwork();
                }

                break;
            case ProposeEvent:
                OnPropose();
                break;
            case EndFaultsEvent:
                OnEndFaults();
                break;
            case StopProposalsEvent:
                _proposalsOn = false;
                break;
            default:
                Violation($"unknown event {next.GetType().Name}");
                break;
        }
    }

    private void OnTick(TickEvent tick)
    {
        SimReplica replica = Replica(tick.Replica);
        if (!replica.Up || replica.Incarnation != tick.Incarnation)
        {
            return;
        }

        Mix(1);
        Mix(replica.Id);
        Step(replica, raft => raft.Tick());
        if (replica.Up && replica.Incarnation == tick.Incarnation)
        {
            Schedule(_now + replica.TickMicroseconds, new TickEvent(replica.Id, replica.Incarnation));
        }
    }

    private void OnDeliver(RaftMessage message)
    {
        SimReplica to = Replica(message.To);
        if (!to.Up || _linkDown[message.From - 1, message.To - 1])
        {
            _dropped++;
            return;
        }

        Mix(2);
        Mix(message.From);
        Mix(message.To);
        Mix(message.Term);
        Mix(KindOf(message));
        Log(message is AppendRequest a
            ? $"{a.From}->{a.To} append term {a.Term} prev {a.PrevIndex}@{a.PrevTerm} entries {a.Entries.Count} commit {a.LeaderCommit}"
            : $"{message.From}->{message.To} {message}");
        Step(to, raft => raft.Receive(message));
    }

    private void Step(SimReplica replica, Action<RaftNode> input)
    {
        try
        {
            input(replica.Raft!);
            Perform(replica);
        }
        catch (RaftSafetyException ex)
        {
            Violation($"replica {replica.Id} halted: {ex.Message}");
        }
        catch (Exception ex)
        {
            Violation($"replica {replica.Id} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Performs the replica's actions in order, as a real driver would.</summary>
    private void Perform(SimReplica replica)
    {
        foreach (RaftAction action in replica.Raft!.TakeActions())
        {
            switch (action)
            {
                case SaveVote vote:
                    if (CrashesMidWrite())
                    {
                        // The vote file is replaced atomically: either the old or the new one survives.
                        if (_random.Chance(0.5))
                        {
                            replica.Term = vote.Term;
                            replica.VotedFor = vote.VotedFor;
                        }

                        CrashDuringWrite(replica);
                        return;
                    }

                    replica.Term = vote.Term;
                    replica.VotedFor = vote.VotedFor;
                    break;

                case WriteLog write:
                    if (replica.RoleSeen == RaftRole.Leader && write.TruncateFrom is not null)
                    {
                        Violation($"leader {replica.Id} cut its own log at {write.TruncateFrom}");
                        return;
                    }

                    if (CrashesMidWrite())
                    {
                        // 0: nothing reached the disk; 1: only the cut did; 2: all of it did.
                        int reached = _random.Next(3);
                        if (reached >= 1 && write.TruncateFrom is long partCut)
                        {
                            Cut(replica, partCut);
                        }

                        if (reached == 2)
                        {
                            AppendToDisk(replica, write.Entries);
                        }

                        CrashDuringWrite(replica);
                        return;
                    }

                    if (write.TruncateFrom is long cut)
                    {
                        Cut(replica, cut);
                    }

                    AppendToDisk(replica, write.Entries);
                    break;

                case SendMessage send:
                    Send(send.Message);
                    break;

                case Commit commit:
                    Apply(replica, commit.Index);
                    break;

                case RoleChanged role:
                    Log($"replica {replica.Id} is {role.Role} in term {role.Term}, leader {role.LeaderId}");
                    OnRoleChanged(replica, role);
                    break;

                default:
                    Violation($"unknown action {action.GetType().Name}");
                    return;
            }

            if (_violations.Count > 0)
            {
                return;
            }
        }

        CheckMemoryMatchesDisk(replica);
    }

    private void Cut(SimReplica replica, long from)
    {
        if (from <= replica.Applied)
        {
            Violation($"replica {replica.Id} cut position {from}, which it had already applied");
            return;
        }

        if (from > replica.Log.Count + 1)
        {
            Violation($"replica {replica.Id} cut at {from}, past the end of its log");
            return;
        }

        int start = (int)(from - 1);
        replica.Log.RemoveRange(start, replica.Log.Count - start);
    }

    private void AppendToDisk(SimReplica replica, IReadOnlyList<RaftEntry> entries)
    {
        foreach (RaftEntry entry in entries)
        {
            if (entry.Index != replica.Log.Count + 1)
            {
                Violation($"replica {replica.Id} wrote position {entry.Index} after {replica.Log.Count}");
                return;
            }

            replica.Log.Add(entry);
        }
    }

    /// <summary>State machine safety: every replica applies the same entry at each position.</summary>
    private void Apply(SimReplica replica, long committed)
    {
        for (long position = replica.Applied + 1; position <= committed; position++)
        {
            if (position > replica.Log.Count)
            {
                Violation($"replica {replica.Id} committed position {position}, but its disk ends at {replica.Log.Count}");
                return;
            }

            RaftEntry entry = replica.Log[(int)(position - 1)];
            ulong hash = EntryHash(entry);
            if (position <= _applied.Count)
            {
                (long term, ulong expected) = _applied[(int)(position - 1)];
                if (term != entry.Term || expected != hash)
                {
                    Violation(
                        $"replicas applied different entries at position {position}: "
                        + $"term {term} first, then term {entry.Term} on replica {replica.Id}");
                    return;
                }
            }
            else
            {
                _applied.Add((entry.Term, hash));
            }

            replica.Applied = position;
        }
    }

    private void OnRoleChanged(SimReplica replica, RoleChanged role)
    {
        replica.RoleSeen = role.Role;
        _highestTerm = Math.Max(_highestTerm, role.Term);
        if (role.Role != RaftRole.Leader)
        {
            return;
        }

        _leadersElected++;

        // Election safety: at most one leader per term.
        if (_leaderOfTerm.TryGetValue(role.Term, out int other) && other != replica.Id)
        {
            Violation($"replicas {other} and {replica.Id} both led term {role.Term}");
            return;
        }

        _leaderOfTerm[role.Term] = replica.Id;

        // Leader completeness: a new leader holds every entry already applied anywhere.
        IReadOnlyList<RaftEntry> log = replica.Raft!.Log;
        for (int i = 0; i < _applied.Count; i++)
        {
            if (i >= log.Count || log[i].Term != _applied[i].Term || EntryHash(log[i]) != _applied[i].Hash)
            {
                Violation($"new leader {replica.Id} of term {role.Term} is missing committed position {i + 1}");
                return;
            }
        }
    }

    private void Send(RaftMessage message)
    {
        _sent++;
        if (_linkDown[message.From - 1, message.To - 1] || (_faultsOn && _random.Chance(_options.DropRate)))
        {
            _dropped++;
            return;
        }

        Schedule(_now + Latency(), new DeliverEvent(message));
        if (_faultsOn && _random.Chance(_options.DuplicateRate))
        {
            Schedule(_now + Latency(), new DeliverEvent(message));
        }
    }

    private void OnCrashEvent()
    {
        if (!_faultsOn)
        {
            return;
        }

        CheckLogsMatch();
        SimReplica[] up = _replicas.Where(r => r.Up).ToArray();
        if (up.Length > 0)
        {
            Crash(up[_random.Next(up.Length)]);
        }

        ScheduleNextCrash();
    }

    private bool CrashesMidWrite() => _faultsOn && _random.Chance(_options.CrashDuringWriteRate);

    private void CrashDuringWrite(SimReplica replica)
    {
        _crashesDuringWrites++;
        Crash(replica);
    }

    private void Crash(SimReplica replica)
    {
        replica.Up = false;
        replica.Raft = null;
        replica.Incarnation++;
        _crashes++;
        Mix(3);
        Mix(replica.Id);
        Log($"replica {replica.Id} crashed");
        long down = Ms(_options.MinDownMs + _random.Next(_options.MaxDownMs - _options.MinDownMs + 1));
        Schedule(_now + down, new RestartEvent(replica.Id));
    }

    private void OnRestart(int id)
    {
        SimReplica replica = Replica(id);
        if (!replica.Up)
        {
            Start(replica);
        }
    }

    /// <summary>Builds the replica's Raft core from what is on its disk, as a real restart would.</summary>
    private void Start(SimReplica replica)
    {
        var state = new RaftDurableState(replica.Term, replica.VotedFor, [.. replica.Log], replica.Applied);
        var options = new RaftOptions
        {
            NodeId = replica.Id,
            Members = _memberIds,
            ElectionTimeoutTicks = _options.ElectionTimeoutTicks,
            HeartbeatTicks = _options.HeartbeatTicks,
            MaxEntriesPerAppend = _options.MaxEntriesPerAppend,
            MaxUncommittedEntries = _options.MaxUncommittedEntries,
            TestFaults = _options.RaftFaults,
        };

        try
        {
            replica.Raft = new RaftNode(options, state, new DeterministicRandom(_random.NextUInt64()));
        }
        catch (ArgumentException ex)
        {
            Violation($"replica {replica.Id} could not restart from its disk: {ex.Message}");
            return;
        }

        replica.Up = true;
        replica.RoleSeen = RaftRole.Follower;
        Log($"replica {replica.Id} started: term {replica.Term}, log {replica.Log.Count}, applied {replica.Applied}");
        Mix(4);
        Mix(replica.Id);
        Schedule(_now + 1 + _random.Next((int)replica.TickMicroseconds), new TickEvent(replica.Id, replica.Incarnation));
    }

    private void OnPartitionEvent()
    {
        if (!_faultsOn || _replicas.Length < 2)
        {
            return;
        }

        CheckLogsMatch();
        HealNetwork();
        _partitionId++;
        _partitions++;
        int n = _replicas.Length;
        switch (_random.Next(3))
        {
            case 0:
                // Cut one replica off in both directions.
                int alone = _random.Next(n);
                for (int other = 0; other < n; other++)
                {
                    if (other != alone)
                    {
                        _linkDown[alone, other] = true;
                        _linkDown[other, alone] = true;
                    }
                }

                break;
            case 1:
                // One way only: messages from one replica to another are lost, replies still arrive.
                int from = _random.Next(n);
                int to = (from + 1 + _random.Next(n - 1)) % n;
                _linkDown[from, to] = true;
                break;
            default:
                // Any mix of broken links.
                for (int a = 0; a < n; a++)
                {
                    for (int b = 0; b < n; b++)
                    {
                        _linkDown[a, b] = a != b && _random.Chance(0.3);
                    }
                }

                break;
        }

        Mix(5);
        Mix(_partitionId);
        long length = Ms(_options.MinPartitionMs + _random.Next(_options.MaxPartitionMs - _options.MinPartitionMs + 1));
        Schedule(_now + length, new HealEvent(_partitionId));
        ScheduleNextPartition();
    }

    private void HealNetwork() => Array.Clear(_linkDown);

    private void OnPropose()
    {
        if (!_proposalsOn)
        {
            return;
        }

        SimReplica[] leaders = _replicas.Where(r => r.Up && r.Raft!.Role == RaftRole.Leader).ToArray();
        if (leaders.Length > 0)
        {
            SimReplica leader = leaders[_random.Next(leaders.Length)];
            int count = 1 + _random.Next(4);
            var payloads = new ReadOnlyMemory<byte>[count];
            for (int i = 0; i < count; i++)
            {
                var bytes = new byte[8 + _random.Next(17)];
                for (int j = 0; j < bytes.Length; j++)
                {
                    bytes[j] = (byte)_random.Next(256);
                }

                payloads[i] = bytes;
            }

            Mix(6);
            Mix(leader.Id);
            Mix(count);
            (long First, long Last)? accepted = null;
            Step(leader, raft => accepted = raft.Propose(payloads));
            if (accepted is null)
            {
                _turnedAway += count;
            }
            else
            {
                _proposed += count;
            }
        }

        Schedule(_now + Ms(1 + _random.Next(_options.ProposalEveryMs * 2)), new ProposeEvent());
    }

    private void OnEndFaults()
    {
        _faultsOn = false;
        HealNetwork();
        foreach (SimReplica replica in _replicas)
        {
            if (!replica.Up)
            {
                Start(replica);
            }
        }

        _appliedWhenFaultsEnded = _applied.Count;
    }

    private void FinalChecks()
    {
        CheckLogsMatch();
        if (_violations.Count > 0)
        {
            return;
        }

        // Liveness: once the faults stop, the cluster settles on one leader and catches up.
        long highest = _replicas.Max(r => r.Raft?.Term ?? r.Term);
        SimReplica[] leaders = _replicas
            .Where(r => r.Up && r.Raft!.Role == RaftRole.Leader && r.Raft.Term == highest)
            .ToArray();
        if (leaders.Length != 1)
        {
            Violation($"after the faults stopped there was no single leader in term {highest}");
            return;
        }

        RaftNode lead = leaders[0].Raft!;
        if (lead.CommitIndex != lead.LastIndex)
        {
            Violation($"leader {lead.Id} committed only {lead.CommitIndex} of {lead.LastIndex} entries after the faults stopped");
            return;
        }

        foreach (SimReplica replica in _replicas)
        {
            if (!replica.Up || replica.Applied != lead.CommitIndex)
            {
                Violation($"replica {replica.Id} applied {replica.Applied}, but the leader committed {lead.CommitIndex}");
                return;
            }
        }

        if (_applied.Count <= _appliedWhenFaultsEnded)
        {
            Violation("nothing new was committed after the faults stopped");
        }
    }

    /// <summary>Log matching: if two logs hold the same term at a position, they agree up to it.</summary>
    private void CheckLogsMatch()
    {
        for (int a = 0; a < _replicas.Length; a++)
        {
            for (int b = a + 1; b < _replicas.Length; b++)
            {
                List<RaftEntry> left = _replicas[a].Log;
                List<RaftEntry> right = _replicas[b].Log;
                int shared = -1;
                for (int i = Math.Min(left.Count, right.Count) - 1; i >= 0; i--)
                {
                    if (left[i].Term == right[i].Term)
                    {
                        shared = i;
                        break;
                    }
                }

                for (int i = 0; i <= shared; i++)
                {
                    if (left[i].Term != right[i].Term || EntryHash(left[i]) != EntryHash(right[i]))
                    {
                        Violation(
                            $"replicas {a + 1} and {b + 1} hold the same term at position {shared + 1} "
                            + $"but differ at position {i + 1}");
                        return;
                    }
                }
            }
        }
    }

    /// <summary>After a full batch of actions, what the core holds must equal what is on disk.</summary>
    private void CheckMemoryMatchesDisk(SimReplica replica)
    {
        RaftNode raft = replica.Raft!;
        if (raft.Term != replica.Term || raft.VotedFor != replica.VotedFor)
        {
            Violation(
                $"replica {replica.Id} holds term {raft.Term} and vote {raft.VotedFor}, "
                + $"but saved term {replica.Term} and vote {replica.VotedFor}");
        }
        else if (raft.LastIndex != replica.Log.Count
            || (replica.Log.Count > 0 && !ReferenceEquals(raft.EntryAt(raft.LastIndex), replica.Log[^1])))
        {
            Violation($"replica {replica.Id} has a different log in memory than on disk");
        }
    }

    private void ScheduleNextCrash()
    {
        if (_options.CrashesPerSecond > 0)
        {
            // Uniform gaps with the right average; no logarithms, so every platform gets the same numbers.
            double seconds = _random.NextDouble() * 2 / _options.CrashesPerSecond;
            Schedule(_now + 1 + (long)(seconds * 1_000_000), new CrashEvent());
        }
    }

    private void ScheduleNextPartition()
    {
        if (_options.PartitionsPerSecond > 0)
        {
            double seconds = _random.NextDouble() * 2 / _options.PartitionsPerSecond;
            Schedule(_now + 1 + (long)(seconds * 1_000_000), new PartitionEvent());
        }
    }

    private long Latency() =>
        Ms(_options.MinLatencyMs + _random.Next(_options.MaxLatencyMs - _options.MinLatencyMs + 1))
        + _random.Next(1000);

    private void Schedule(long time, SimEvent next) => _queue.Enqueue(next, (time, _sequence++));

    private SimReplica Replica(int id) => _replicas[id - 1];

    private void Log(string line) => _log?.Invoke($"{_now / 1000.0,10:F3} ms  {line}");

    /// <summary>For a replay log: each replica's view at the end.</summary>
    private void LogFinalState()
    {
        foreach (SimReplica r in _replicas)
        {
            if (r.Raft is null)
            {
                Log($"replica {r.Id}: down");
                continue;
            }

            Log($"replica {r.Id}: {r.Raft.Role} term {r.Raft.Term} commit {r.Raft.CommitIndex} last {r.Raft.LastIndex} applied {r.Applied} leader {r.Raft.LeaderId}");
            if (r.Raft.Role == RaftRole.Leader)
            {
                foreach (int peer in _memberIds.Where(id => id != r.Id))
                {
                    Log($"  leader's view of {peer}: {r.Raft.DescribeFollower(peer)}");
                }
            }
        }
    }

    private void Violation(string message)
    {
        _violations.Add($"at {_now / 1000.0:F3} ms: {message}");
    }

    private void Mix(long value)
    {
        unchecked
        {
            ulong v = (ulong)value;
            for (int i = 0; i < 8; i++)
            {
                _trace ^= (byte)(v >> (i * 8));
                _trace *= FnvPrime;
            }
        }
    }

    private static ulong EntryHash(RaftEntry entry)
    {
        unchecked
        {
            ulong hash = FnvOffset;
            hash = (hash ^ (byte)entry.Kind) * FnvPrime;
            for (int i = 0; i < 8; i++)
            {
                hash = (hash ^ (byte)(entry.Term >> (i * 8))) * FnvPrime;
            }

            foreach (byte b in entry.Payload.Span)
            {
                hash = (hash ^ b) * FnvPrime;
            }

            return hash;
        }
    }

    private static long KindOf(RaftMessage message) => message switch
    {
        PreVoteRequest => 1,
        PreVoteResponse => 2,
        VoteRequest => 3,
        VoteResponse => 4,
        AppendRequest => 5,
        AppendResponse => 6,
        _ => 0,
    };

    private static long Ms(long milliseconds) => milliseconds * 1000;

    private static void Validate(SimulationOptions o)
    {
        static void Require(bool ok, string what)
        {
            if (!ok)
            {
                throw new ArgumentException($"Invalid simulation options: {what}.");
            }
        }

        Require(o.Replicas >= 1, "at least one replica");
        Require(o.TickMs >= 1, "TickMs at least 1");
        Require(o.FaultMs >= 0 && o.SettleMs >= 2, "non-negative fault time and some settle time");
        Require(
            o.ProposalsAfterFaultsMs >= 1 && o.ProposalsAfterFaultsMs < o.SettleMs,
            "clients that keep writing for part, not all, of the settle time");
        Require(o.MinLatencyMs >= 0 && o.MaxLatencyMs >= o.MinLatencyMs, "latency range");
        Require(o.MinDownMs >= 0 && o.MaxDownMs >= o.MinDownMs, "down-time range");
        Require(o.MinPartitionMs >= 0 && o.MaxPartitionMs >= o.MinPartitionMs, "partition-length range");
        Require(o.ProposalEveryMs >= 1, "ProposalEveryMs at least 1");
        Require(o.MaxClockDrift is >= 0 and < 1, "clock drift between 0 and 1");
        Require(
            o.DropRate is >= 0 and <= 1 && o.DuplicateRate is >= 0 and <= 1 && o.CrashDuringWriteRate is >= 0 and <= 1,
            "probabilities between 0 and 1");
        Require(o.CrashesPerSecond >= 0 && o.PartitionsPerSecond >= 0, "non-negative fault rates");
        Require(o.HeartbeatTicks >= 1 && o.ElectionTimeoutTicks > o.HeartbeatTicks, "election timeout longer than the heartbeat");
        Require(
            (long)o.ElectionTimeoutTicks * o.TickMs >= 2L * o.MaxLatencyMs,
            "an election timeout of at least one longest round trip, or Raft can never elect a leader");
    }

    private abstract record SimEvent;

    private sealed record TickEvent(int Replica, int Incarnation) : SimEvent;

    private sealed record DeliverEvent(RaftMessage Message) : SimEvent;

    private sealed record CrashEvent : SimEvent;

    private sealed record RestartEvent(int Replica) : SimEvent;

    private sealed record PartitionEvent : SimEvent;

    private sealed record HealEvent(long PartitionId) : SimEvent;

    private sealed record ProposeEvent : SimEvent;

    private sealed record EndFaultsEvent : SimEvent;

    private sealed record StopProposalsEvent : SimEvent;
}
