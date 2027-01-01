using System.Text;

namespace Ledger.Consensus.Tests;

/// <summary>What a replica has saved, kept in memory for tests.</summary>
internal sealed class MemoryDisk
{
    public long Term { get; set; }

    public int? VotedFor { get; set; }

    public List<RaftEntry> Log { get; } = [];

    public long Committed { get; set; }

    public RaftDurableState ToState() => new(Term, VotedFor, [.. Log], Committed);
}

/// <summary>
/// A cluster driven by hand: messages wait in a queue until the test delivers them,
/// and any link can be cut. Nothing happens unless the test makes it happen.
/// </summary>
internal sealed class ManualCluster
{
    private readonly Dictionary<int, RaftNode> _nodes = [];
    private readonly Dictionary<int, MemoryDisk> _disks = [];
    private readonly HashSet<(int From, int To)> _cut = [];
    private readonly Func<RaftOptions, RaftOptions> _configure;
    private readonly ulong _seed;

    public ManualCluster(
        int size,
        Func<RaftOptions, RaftOptions>? configure = null,
        Func<int, MemoryDisk>? disks = null,
        ulong seed = 1)
    {
        Members = Enumerable.Range(1, size).ToArray();
        _configure = configure ?? (o => o);
        _seed = seed;
        foreach (int id in Members)
        {
            _disks[id] = disks?.Invoke(id) ?? new MemoryDisk();
            Start(id);
        }
    }

    public int[] Members { get; }

    public List<RaftMessage> InFlight { get; } = [];

    public RaftNode this[int id] => _nodes[id];

    public MemoryDisk Disk(int id) => _disks[id];

    public RaftOptions OptionsFor(int id) =>
        _configure(new RaftOptions { NodeId = id, Members = Members, ElectionTimeoutTicks = 10, HeartbeatTicks = 2 });

    /// <summary>Rebuilds a replica from its disk, as after a crash.</summary>
    public void Restart(int id) => Start(id);

    public void Tick(int id)
    {
        _nodes[id].Tick();
        Perform(id);
    }

    public void TickAll()
    {
        foreach (int id in Members)
        {
            Tick(id);
        }
    }

    /// <summary>Delivers the oldest message in flight. Returns false if none is left.</summary>
    public bool DeliverNext()
    {
        if (InFlight.Count == 0)
        {
            return false;
        }

        RaftMessage message = InFlight[0];
        InFlight.RemoveAt(0);
        if (!_cut.Contains((message.From, message.To)))
        {
            Inject(message);
        }

        return true;
    }

    /// <summary>Delivers messages until none are left, calling check after each one.</summary>
    public void DeliverAll(Action? check = null)
    {
        for (int i = 0; i < 100_000 && DeliverNext(); i++)
        {
            check?.Invoke();
        }
    }

    /// <summary>Hands a message straight to its replica.</summary>
    public void Inject(RaftMessage message)
    {
        _nodes[message.To].Receive(message);
        Perform(message.To);
    }

    /// <summary>Ticks every replica, then delivers everything, the given number of times.</summary>
    public void Step(int rounds = 1, Action? check = null)
    {
        for (int i = 0; i < rounds; i++)
        {
            TickAll();
            DeliverAll(check);
        }
    }

    public int ElectLeader()
    {
        for (int round = 0; round < 1_000; round++)
        {
            Step();
            int[] leaders = Members.Where(id => _nodes[id].Role == RaftRole.Leader).ToArray();
            if (leaders.Length == 1)
            {
                return leaders[0];
            }
        }

        throw new InvalidOperationException("No leader was elected.");
    }

    public (long First, long Last)? Propose(int id, params string[] payloads)
    {
        var result = _nodes[id].Propose(payloads.Select(p => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(p)).ToArray());
        Perform(id);
        return result;
    }

    public void Isolate(int id)
    {
        foreach (int other in Members.Where(m => m != id))
        {
            _cut.Add((id, other));
            _cut.Add((other, id));
        }
    }

    public void Heal() => _cut.Clear();

    /// <summary>Performs the replica's actions in order, as a real driver would.</summary>
    private void Perform(int id)
    {
        MemoryDisk disk = _disks[id];
        foreach (RaftAction action in _nodes[id].TakeActions())
        {
            switch (action)
            {
                case SaveVote vote:
                    disk.Term = vote.Term;
                    disk.VotedFor = vote.VotedFor;
                    break;
                case WriteLog write:
                    if (write.TruncateFrom is long cut)
                    {
                        disk.Log.RemoveRange((int)(cut - 1), disk.Log.Count - (int)(cut - 1));
                    }

                    disk.Log.AddRange(write.Entries);
                    break;
                case SendMessage send:
                    if (!_cut.Contains((send.Message.From, send.Message.To)))
                    {
                        InFlight.Add(send.Message);
                    }

                    break;
                case Commit commit:
                    disk.Committed = commit.Index;
                    break;
            }
        }
    }

    private void Start(int id)
    {
        _nodes[id] = new RaftNode(OptionsFor(id), _disks[id].ToState(), new DeterministicRandom((_seed * 1_000) + (ulong)id));
    }
}
