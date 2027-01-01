using System.Text;

namespace Ledger.Consensus.Tests;

public sealed class RaftNodeTests
{
    private static RaftEntry Entry(long index, long term, string payload = "x") =>
        new(index, term, RaftEntryKind.Command, Encoding.UTF8.GetBytes(payload));

    private static RaftNode Node(int id, long term = 0, int? votedFor = null, RaftEntry[]? log = null, long committed = 0) =>
        new(
            new RaftOptions { NodeId = id, Members = [1, 2, 3], ElectionTimeoutTicks = 10, HeartbeatTicks = 2 },
            new RaftDurableState(term, votedFor, log ?? [], committed),
            new DeterministicRandom(7));

    private static int IndexOf(IReadOnlyList<RaftAction> actions, Func<RaftAction, bool> match)
    {
        for (int i = 0; i < actions.Count; i++)
        {
            if (match(actions[i]))
            {
                return i;
            }
        }

        return -1;
    }

    [Fact]
    public void SingleReplicaLeadsAndCommitsOnItsOwn()
    {
        var cluster = new ManualCluster(1);
        int leader = cluster.ElectLeader();

        Assert.Equal((2L, 3L), cluster.Propose(leader, "a", "b"));
        Assert.Equal(3, cluster[leader].CommitIndex);
        Assert.Equal(3, cluster.Disk(leader).Committed);
    }

    [Fact]
    public void ThreeReplicasElectOneLeaderAndAllApplyTheSameEntries()
    {
        var cluster = new ManualCluster(3);
        int leader = cluster.ElectLeader();
        cluster.Propose(leader, "a", "b", "c");
        cluster.Step(3);

        Assert.Single(cluster.Members, id => cluster[id].Role == RaftRole.Leader);
        foreach (int id in cluster.Members)
        {
            Assert.Equal(4, cluster[id].CommitIndex);
            Assert.Equal(
                ["a", "b", "c"],
                cluster.Disk(id).Log.Skip(1).Select(e => Encoding.UTF8.GetString(e.Payload.Span)));
        }
    }

    [Fact]
    public void NewLeaderStartsItsTermWithANewTermEntry()
    {
        var cluster = new ManualCluster(3);
        int leader = cluster.ElectLeader();
        cluster.Step(2);

        RaftEntry first = cluster[leader].EntryAt(1);
        Assert.Equal(RaftEntryKind.NewTerm, first.Kind);
        Assert.Equal(cluster[leader].Term, first.Term);
        Assert.Equal(1, cluster[leader].CommitIndex);
    }

    [Fact]
    public void VoteIsSavedBeforeItIsSent()
    {
        RaftNode node = Node(1);
        node.Receive(new VoteRequest(2, 1, 1, 0, 0));
        IReadOnlyList<RaftAction> actions = node.TakeActions();

        int saved = IndexOf(actions, a => a is SaveVote { Term: 1, VotedFor: 2 });
        int sent = IndexOf(actions, a => a is SendMessage { Message: VoteResponse { Granted: true } });
        Assert.True(saved >= 0, "the vote was never saved");
        Assert.True(sent > saved, "the vote was sent before it was saved");
    }

    [Fact]
    public void RestartedReplicaRemembersWhomItVotedFor()
    {
        RaftNode restarted = Node(1, term: 5, votedFor: 2);
        restarted.Receive(new VoteRequest(3, 1, 5, 0, 0));

        Assert.Contains(restarted.TakeActions(), a => a is SendMessage { Message: VoteResponse { Granted: false } });
        Assert.Equal(2, restarted.VotedFor);
    }

    [Fact]
    public void NoVoteForACandidateWhoseLogIsBehind()
    {
        RaftNode node = Node(1, term: 2, log: [Entry(1, 1), Entry(2, 2)]);

        node.Receive(new VoteRequest(2, 1, 3, LastIndex: 5, LastTerm: 1));
        node.Receive(new VoteRequest(3, 1, 3, LastIndex: 1, LastTerm: 2));

        Assert.All(
            node.TakeActions().OfType<SendMessage>().Select(s => s.Message).OfType<VoteResponse>(),
            r => Assert.False(r.Granted));
    }

    [Fact]
    public void FollowerReplacesItsUncommittedTailWithTheLeadersEntries()
    {
        RaftNode node = Node(1, term: 2, log: [Entry(1, 1), Entry(2, 1), Entry(3, 2)], committed: 2);

        node.Receive(new AppendRequest(2, 1, 3, PrevIndex: 2, PrevTerm: 1, [Entry(3, 3), Entry(4, 3)], LeaderCommit: 2));
        IReadOnlyList<RaftAction> actions = node.TakeActions();

        WriteLog write = Assert.Single(actions.OfType<WriteLog>());
        Assert.Equal(3, write.TruncateFrom);
        Assert.Equal([3L, 4L], write.Entries.Select(e => e.Index));
        Assert.Equal(3, node.EntryAt(3).Term);
        var reply = (AppendResponse)Assert.Single(actions.OfType<SendMessage>()).Message;
        Assert.True(reply.Success);
        Assert.Equal(4, reply.Index);
    }

    [Fact]
    public void FollowerNeverCutsACommittedEntry()
    {
        RaftNode node = Node(1, term: 2, log: [Entry(1, 1), Entry(2, 1), Entry(3, 2)], committed: 3);

        Assert.Throws<RaftSafetyException>(() =>
            node.Receive(new AppendRequest(2, 1, 3, PrevIndex: 2, PrevTerm: 1, [Entry(3, 3)], LeaderCommit: 3)));
    }

    [Fact]
    public void LateCopyOfAnOlderRequestCutsNothing()
    {
        RaftNode node = Node(1, term: 1, log: [Entry(1, 1), Entry(2, 1), Entry(3, 1)]);

        node.Receive(new AppendRequest(2, 1, 1, PrevIndex: 1, PrevTerm: 1, [Entry(2, 1)], LeaderCommit: 0));
        IReadOnlyList<RaftAction> actions = node.TakeActions();

        Assert.Empty(actions.OfType<WriteLog>());
        Assert.Equal(3, node.LastIndex);
        var reply = (AppendResponse)Assert.Single(actions.OfType<SendMessage>()).Message;
        Assert.Equal(2, reply.Index);
    }

    /// <summary>
    /// Question 5: replica 1 leads term 4 with an entry from term 2 at position 2.
    /// Copying that entry onto a majority must not commit it; only the leader's own
    /// new-term entry reaching a majority does, and position 2 commits with it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OldTermEntryCommitsOnlyWithTheLeadersOwnEntry(bool injectBug)
    {
        MemoryDisk DiskFor(int id)
        {
            var disk = new MemoryDisk { Term = 3, Committed = 1 };
            disk.Log.Add(Entry(1, 1));
            if (id == 1)
            {
                disk.Log.Add(Entry(2, 2, "X"));
            }
            else if (id == 2)
            {
                disk.Log.Add(Entry(2, 3, "Y"));
            }

            return disk;
        }

        var cluster = new ManualCluster(
            3,
            o => o with
            {
                MaxEntriesPerAppend = 1,
                TestFaults = injectBug ? RaftTestFaults.CommitOldTermEntriesByCount : RaftTestFaults.None,
            },
            DiskFor);
        cluster.Isolate(2);

        bool committedTooEarly = false;
        void Check()
        {
            if (cluster[1].CommitIndex >= 2 && cluster[3].LastIndex < 3)
            {
                committedTooEarly = true;
            }
        }

        for (int round = 0; round < 200 && cluster[1].CommitIndex < 3; round++)
        {
            cluster.Step(check: Check);
        }

        Assert.Equal(RaftRole.Leader, cluster[1].Role);
        Assert.Equal(3, cluster[1].CommitIndex);
        Assert.Equal(injectBug, committedTooEarly);
    }

    [Fact]
    public void CutOffReplicaDoesNotRaiseItsTerm()
    {
        var cluster = new ManualCluster(3);
        int leader = cluster.ElectLeader();
        long term = cluster[leader].Term;
        int alone = cluster.Members.First(id => id != leader);

        cluster.Isolate(alone);
        cluster.Step(300);
        Assert.Equal(term, cluster[alone].Term);

        cluster.Heal();
        cluster.Step(20);
        Assert.Equal(RaftRole.Leader, cluster[leader].Role);
        Assert.Equal(term, cluster[leader].Term);
        Assert.Equal(leader, cluster[alone].LeaderId);
    }

    [Fact]
    public void WithoutPreVoteACutOffReplicaDisruptsTheLeaderWhenItReturns()
    {
        var cluster = new ManualCluster(3, o => o with { PreVote = false });
        int leader = cluster.ElectLeader();
        long term = cluster[leader].Term;
        int alone = cluster.Members.First(id => id != leader);

        cluster.Isolate(alone);
        cluster.Step(300);
        Assert.True(cluster[alone].Term > term + 10);

        cluster.Heal();
        cluster.Step(50);
        Assert.True(cluster[leader].Term > term, "the old leader should have been pushed into a new term");
    }

    [Fact]
    public void LeaderThatCannotHearAMajorityStepsDown()
    {
        var cluster = new ManualCluster(3);
        int leader = cluster.ElectLeader();

        cluster.Isolate(leader);
        cluster.Step(25);

        Assert.NotEqual(RaftRole.Leader, cluster[leader].Role);
    }

    [Fact]
    public void HigherTermVoteRequestIsIgnoredWhileTheLeaderIsAlive()
    {
        var cluster = new ManualCluster(3);
        int leader = cluster.ElectLeader();
        long term = cluster[leader].Term;
        int[] followers = cluster.Members.Where(id => id != leader).ToArray();

        cluster.Inject(new VoteRequest(followers[1], followers[0], term + 5, LastIndex: 100, LastTerm: term + 4));

        Assert.Equal(term, cluster[followers[0]].Term);
        Assert.DoesNotContain(cluster.InFlight, m => m is VoteResponse);
    }

    [Fact]
    public void BusyLeaderTurnsProposalsAwayUntilFollowersCatchUp()
    {
        var cluster = new ManualCluster(3, o => o with { MaxUncommittedEntries = 5 });
        int leader = cluster.ElectLeader();
        cluster.Step(2);
        foreach (int follower in cluster.Members.Where(id => id != leader))
        {
            cluster.Isolate(follower);
        }

        for (int i = 0; i < 5; i++)
        {
            Assert.NotNull(cluster.Propose(leader, $"p{i}"));
        }

        Assert.True(cluster[leader].IsBusy);
        Assert.Null(cluster.Propose(leader, "one too many"));

        // The batches sent while the followers were cut off were lost. The leader
        // sends them again once a full election timeout (10 ticks) passes without an answer.
        cluster.Heal();
        cluster.Step(15);
        Assert.False(cluster[leader].IsBusy);
        Assert.NotNull(cluster.Propose(leader, "fits again"));
    }

    [Fact]
    public void AtMostOneBatchIsOnItsWayToEachFollower()
    {
        var cluster = new ManualCluster(3, o => o with { MaxEntriesPerAppend = 2 });
        int leader = cluster.ElectLeader();
        cluster.Step(2);

        void Check()
        {
            foreach (int follower in cluster.Members.Where(id => id != leader))
            {
                int batches = cluster.InFlight.Count(m => m is AppendRequest { Entries.Count: > 0 } a && a.To == follower);
                Assert.True(batches <= 1, $"{batches} batches on their way to replica {follower}");
            }
        }

        for (int i = 0; i < 10; i++)
        {
            cluster.Propose(leader, $"p{i}");
            Check();
        }

        cluster.Step(15, Check);
        foreach (int id in cluster.Members)
        {
            Assert.Equal(11, cluster[id].CommitIndex);
        }
    }

    [Fact]
    public void SameSeedChoosesTheSameElectionTimeouts()
    {
        static long ElectedTerm(ulong seed)
        {
            var cluster = new ManualCluster(3, seed: seed);
            return cluster.ElectLeader() * 1000L + cluster.Members.Sum(id => cluster[id].Term);
        }

        Assert.Equal(ElectedTerm(5), ElectedTerm(5));
    }
}
