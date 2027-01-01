namespace Ledger.Consensus;

/// <summary>
/// Raft as a pure state machine. Give it events with <see cref="Tick"/>,
/// <see cref="Receive"/> and <see cref="Propose"/>, then collect what it asks for
/// with <see cref="TakeActions"/>. It never uses threads, I/O or the clock, and its
/// only randomness comes from the generator passed in, so the same events always
/// produce the same actions.
/// </summary>
/// <remarks>
/// The driver must perform actions in order, and every save must be durable before
/// any later action is performed. That is what makes "save the vote, then send it"
/// and "write the entries, then acknowledge them" hold.
/// </remarks>
public sealed class RaftNode
{
    private const int NeverHeard = int.MaxValue;

    private readonly RaftOptions _options;
    private readonly DeterministicRandom _random;
    private readonly List<RaftEntry> _log;
    private readonly List<RaftAction> _actions = [];
    private readonly int[] _peers;
    private readonly long[] _nextIndex;
    private readonly long[] _matchIndex;
    private readonly bool[] _recentlyActive;
    private readonly long[] _batchInFlightTo;
    private readonly long[] _batchSentAt;
    private readonly bool?[] _votes;
    private readonly int _quorum;

    private int _electionElapsed;
    private int _electionTimeout;
    private int _heartbeatElapsed;
    private int _ticksSinceLeaderContact = NeverHeard;
    private long _announcedTerm;
    private long _ticks;

    public RaftNode(RaftOptions options, RaftDurableState state, DeterministicRandom random)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(random);
        options.Validate();
        ValidateState(options, state);

        _options = options;
        _random = random;
        Id = options.NodeId;
        _peers = options.Members.Where(m => m != options.NodeId).Order().ToArray();
        _nextIndex = new long[_peers.Length];
        _matchIndex = new long[_peers.Length];
        _recentlyActive = new bool[_peers.Length];
        _batchInFlightTo = new long[_peers.Length];
        _batchSentAt = new long[_peers.Length];
        _votes = new bool?[_peers.Length];
        _quorum = (options.Members.Count / 2) + 1;

        Term = state.Term;
        VotedFor = state.VotedFor;
        _log = [.. state.Log];
        CommitIndex = state.KnownCommitted;
        Role = RaftRole.Follower;
        _announcedTerm = Term;
        ResetElectionTimer();
    }

    public int Id { get; }

    public long Term { get; private set; }

    public int? VotedFor { get; private set; }

    public RaftRole Role { get; private set; }

    public int? LeaderId { get; private set; }

    public long CommitIndex { get; private set; }

    public long LastIndex => _log.Count;

    public long LastTerm => _log.Count == 0 ? 0 : _log[^1].Term;

    public IReadOnlyList<RaftEntry> Log => _log.AsReadOnly();

    /// <summary>True when this replica leads but is too far ahead of what is committed to accept more.</summary>
    public bool IsBusy => Role == RaftRole.Leader && LastIndex - CommitIndex >= _options.MaxUncommittedEntries;

    public RaftEntry EntryAt(long index)
    {
        if (index < 1 || index > LastIndex)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "No entry at that position.");
        }

        return _log[(int)(index - 1)];
    }

    /// <summary>For debugging a replay: what the leader believes about one follower.</summary>
    internal string DescribeFollower(int peer)
    {
        int slot = PeerSlot(peer);
        return slot < 0
            ? "not a peer"
            : $"next {_nextIndex[slot]}, match {_matchIndex[slot]}, batch to {_batchInFlightTo[slot]} sent at tick {_batchSentAt[slot]} (now {_ticks})";
    }

    /// <summary>Returns the actions asked for since the last call, in order.</summary>
    public IReadOnlyList<RaftAction> TakeActions()
    {
        if (_actions.Count == 0)
        {
            return [];
        }

        RaftAction[] taken = [.. _actions];
        _actions.Clear();
        return taken;
    }

    /// <summary>One unit of time has passed.</summary>
    public void Tick()
    {
        _ticks++;
        if (_ticksSinceLeaderContact < NeverHeard)
        {
            _ticksSinceLeaderContact++;
        }

        _electionElapsed++;

        if (Role == RaftRole.Leader)
        {
            if (_electionElapsed >= _options.ElectionTimeoutTicks)
            {
                _electionElapsed = 0;
                if (_options.CheckQuorum && !QuorumRecentlyActive())
                {
                    BecomeFollower(Term, leaderId: null);
                    return;
                }

                Array.Clear(_recentlyActive);
            }

            _heartbeatElapsed++;
            if (_heartbeatElapsed >= _options.HeartbeatTicks)
            {
                _heartbeatElapsed = 0;
                BroadcastAppend(heartbeatIfBusy: true);
            }

            return;
        }

        if (_electionElapsed >= _electionTimeout)
        {
            StartElection();
        }
    }

    /// <summary>
    /// Appends commands to the log if this replica leads. Returns the positions they
    /// were given, or null if it does not lead or <see cref="IsBusy"/>. A position is
    /// not a promise: only a <see cref="Commit"/> action says the entry will stay.
    /// </summary>
    public (long First, long Last)? Propose(IReadOnlyList<ReadOnlyMemory<byte>> payloads)
    {
        ArgumentNullException.ThrowIfNull(payloads);
        if (Role != RaftRole.Leader || payloads.Count == 0 || IsBusy)
        {
            return null;
        }

        long first = LastIndex + 1;
        var entries = new RaftEntry[payloads.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i] = new RaftEntry(first + i, Term, RaftEntryKind.Command, payloads[i].ToArray());
        }

        AppendAsLeader(entries);
        return (first, first + entries.Length - 1);
    }

    public void Receive(RaftMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.To != Id)
        {
            throw new ArgumentException($"Message for replica {message.To} given to replica {Id}.", nameof(message));
        }

        if (PeerSlot(message.From) < 0)
        {
            return;
        }

        if (message.Term > Term)
        {
            switch (message)
            {
                case PreVoteRequest:
                case PreVoteResponse { Granted: true }:
                    // Asking about a future term changes nothing here.
                    break;
                case VoteRequest when InLease():
                    // A live leader exists, so this request can only disrupt it.
                    return;
                default:
                    BecomeFollower(message.Term, message is AppendRequest ? message.From : null);
                    break;
            }
        }
        else if (message.Term < Term)
        {
            switch (message)
            {
                case AppendRequest:
                    // Tell an old leader that a newer term exists, so it steps down.
                    Send(new AppendResponse(Id, message.From, Term, false, 0));
                    return;
                case PreVoteRequest:
                    Send(new PreVoteResponse(Id, message.From, Term, false));
                    return;
                case VoteRequest:
                    Send(new VoteResponse(Id, message.From, Term, false));
                    return;
                default:
                    // An answer from an older term.
                    return;
            }
        }

        switch (message)
        {
            case PreVoteRequest m:
                HandlePreVoteRequest(m);
                break;
            case PreVoteResponse m:
                HandlePreVoteResponse(m);
                break;
            case VoteRequest m:
                HandleVoteRequest(m);
                break;
            case VoteResponse m:
                HandleVoteResponse(m);
                break;
            case AppendRequest m:
                HandleAppendRequest(m);
                break;
            case AppendResponse m:
                HandleAppendResponse(m);
                break;
            default:
                throw new ArgumentException($"Unknown message type {message.GetType().Name}.", nameof(message));
        }
    }

    private void HandlePreVoteRequest(PreVoteRequest m)
    {
        bool upToDate = _options.TestFaults.HasFlag(RaftTestFaults.SkipLogUpToDateCheck)
            || IsUpToDate(m.LastIndex, m.LastTerm);
        bool grant = m.Term > Term && !HeardFromLeaderRecently() && upToDate;
        Send(new PreVoteResponse(Id, m.From, grant ? m.Term : Term, grant));
    }

    private void HandlePreVoteResponse(PreVoteResponse m)
    {
        if (Role != RaftRole.PreCandidate || (m.Granted && m.Term != Term + 1))
        {
            return;
        }

        _votes[PeerSlot(m.From)] = m.Granted;
        if (CountVotes(granted: true) >= _quorum)
        {
            BecomeCandidate();
        }
        else if (CountVotes(granted: false) >= _quorum)
        {
            BecomeFollower(Term, leaderId: null);
        }
    }

    private void HandleVoteRequest(VoteRequest m)
    {
        bool canVote = VotedFor is null || VotedFor == m.From;
        bool upToDate = _options.TestFaults.HasFlag(RaftTestFaults.SkipLogUpToDateCheck)
            || IsUpToDate(m.LastIndex, m.LastTerm);

        if (!canVote || !upToDate)
        {
            Send(new VoteResponse(Id, m.From, Term, false));
            return;
        }

        bool changed = VotedFor != m.From;
        if (_options.TestFaults.HasFlag(RaftTestFaults.ReplyBeforeSavingVote))
        {
            Send(new VoteResponse(Id, m.From, Term, true));
            VotedFor = m.From;
            if (changed)
            {
                PersistVote();
            }
        }
        else
        {
            VotedFor = m.From;
            if (changed)
            {
                PersistVote();
            }

            Send(new VoteResponse(Id, m.From, Term, true));
        }

        ResetElectionTimer();
    }

    private void HandleVoteResponse(VoteResponse m)
    {
        if (Role != RaftRole.Candidate)
        {
            return;
        }

        _votes[PeerSlot(m.From)] = m.Granted;
        if (CountVotes(granted: true) >= _quorum)
        {
            BecomeLeader();
        }
        else if (CountVotes(granted: false) >= _quorum)
        {
            BecomeFollower(Term, leaderId: null);
        }
    }

    private void HandleAppendRequest(AppendRequest m)
    {
        if (Role == RaftRole.Leader)
        {
            throw new RaftSafetyException(
                $"Replica {Id} leads term {Term} but replica {m.From} sent entries in the same term.");
        }

        for (int i = 0; i < m.Entries.Count; i++)
        {
            if (m.Entries[i].Index != m.PrevIndex + 1 + i)
            {
                throw new ArgumentException("Entries must follow PrevIndex without gaps.", nameof(m));
            }
        }

        if (Role != RaftRole.Follower || LeaderId != m.From)
        {
            BecomeFollower(Term, m.From);
        }

        _electionElapsed = 0;
        _ticksSinceLeaderContact = 0;

        if (m.PrevIndex > LastIndex)
        {
            Send(new AppendResponse(Id, m.From, Term, false, LastIndex));
            return;
        }

        if (m.PrevIndex > 0 && TermAt(m.PrevIndex) != m.PrevTerm)
        {
            if (m.PrevIndex <= CommitIndex)
            {
                throw new RaftSafetyException(
                    $"Replica {Id}: committed entry {m.PrevIndex} has term {TermAt(m.PrevIndex)}, "
                    + $"but leader {m.From} says term {m.PrevTerm}.");
            }

            // Skip back over the whole conflicting term in one round trip.
            long conflictTerm = TermAt(m.PrevIndex);
            long first = m.PrevIndex;
            while (first > 1 && TermAt(first - 1) == conflictTerm)
            {
                first--;
            }

            Send(new AppendResponse(Id, m.From, Term, false, Math.Max(first - 1, CommitIndex)));
            return;
        }

        long? truncateFrom = null;
        int skip = 0;
        for (; skip < m.Entries.Count; skip++)
        {
            RaftEntry entry = m.Entries[skip];
            if (entry.Index > LastIndex)
            {
                break;
            }

            if (TermAt(entry.Index) != entry.Term)
            {
                if (entry.Index <= CommitIndex)
                {
                    throw new RaftSafetyException($"Replica {Id} was asked to cut committed entry {entry.Index}.");
                }

                truncateFrom = entry.Index;
                break;
            }
        }

        var append = new List<RaftEntry>(m.Entries.Count - skip);
        for (int i = skip; i < m.Entries.Count; i++)
        {
            append.Add(m.Entries[i]);
        }

        if (truncateFrom is long cut)
        {
            _log.RemoveRange((int)(cut - 1), _log.Count - (int)(cut - 1));
        }

        if (truncateFrom is not null || append.Count > 0)
        {
            _log.AddRange(append);
            _actions.Add(new WriteLog(truncateFrom, append));
        }

        long lastNew = m.PrevIndex + m.Entries.Count;
        long commit = Math.Min(m.LeaderCommit, lastNew);
        if (commit > CommitIndex)
        {
            CommitIndex = commit;
            _actions.Add(new Commit(commit));
        }

        Send(new AppendResponse(Id, m.From, Term, true, lastNew));
    }

    private void HandleAppendResponse(AppendResponse m)
    {
        if (Role != RaftRole.Leader)
        {
            return;
        }

        int slot = PeerSlot(m.From);
        _recentlyActive[slot] = true;

        // A failure, or a success that covers the batch, means the batch is no longer on its way.
        if (!m.Success || m.Index >= _batchInFlightTo[slot])
        {
            _batchInFlightTo[slot] = 0;
        }

        if (m.Success)
        {
            if (m.Index > LastIndex)
            {
                throw new RaftSafetyException(
                    $"Replica {m.From} claims to match leader {Id} up to {m.Index}, past its last entry {LastIndex}.");
            }

            if (m.Index > _matchIndex[slot])
            {
                _matchIndex[slot] = m.Index;
            }

            if (_nextIndex[slot] <= _matchIndex[slot])
            {
                _nextIndex[slot] = _matchIndex[slot] + 1;
            }

            AdvanceCommit();
        }
        else
        {
            // Never go below what is known to match; ignore hints older than the current guess.
            long next = Math.Min(_nextIndex[slot], m.Index + 1);
            _nextIndex[slot] = Math.Max(next, _matchIndex[slot] + 1);
        }

        if (_nextIndex[slot] <= LastIndex)
        {
            SendAppend(slot, heartbeatIfBusy: false);
        }
    }

    private void StartElection()
    {
        if (_options.PreVote)
        {
            BecomePreCandidate();
        }
        else
        {
            BecomeCandidate();
        }
    }

    private void BecomePreCandidate()
    {
        SetRole(RaftRole.PreCandidate, leaderId: null);
        ResetElectionTimer();
        Array.Clear(_votes);
        if (CountVotes(granted: true) >= _quorum)
        {
            BecomeCandidate();
            return;
        }

        foreach (int peer in _peers)
        {
            Send(new PreVoteRequest(Id, peer, Term + 1, LastIndex, LastTerm));
        }
    }

    private void BecomeCandidate()
    {
        Term++;
        VotedFor = Id;
        PersistVote();
        SetRole(RaftRole.Candidate, leaderId: null);
        ResetElectionTimer();
        Array.Clear(_votes);
        if (CountVotes(granted: true) >= _quorum)
        {
            BecomeLeader();
            return;
        }

        foreach (int peer in _peers)
        {
            Send(new VoteRequest(Id, peer, Term, LastIndex, LastTerm));
        }
    }

    private void BecomeLeader()
    {
        SetRole(RaftRole.Leader, Id);
        for (int i = 0; i < _peers.Length; i++)
        {
            _nextIndex[i] = LastIndex + 1;
            _matchIndex[i] = 0;
            _recentlyActive[i] = false;
            _batchInFlightTo[i] = 0;
        }

        _electionElapsed = 0;
        _heartbeatElapsed = 0;
        _log.Add(RaftEntry.NewTerm(LastIndex + 1, Term));
        _actions.Add(new WriteLog(null, [_log[^1]]));
        AdvanceCommit();
        BroadcastAppend(heartbeatIfBusy: true);
    }

    private void BecomeFollower(long term, int? leaderId)
    {
        if (term > Term)
        {
            Term = term;
            VotedFor = null;
            PersistVote();
        }

        SetRole(RaftRole.Follower, leaderId);
        if (leaderId is not null)
        {
            _ticksSinceLeaderContact = 0;
        }

        ResetElectionTimer();
    }

    private void AppendAsLeader(RaftEntry[] entries)
    {
        _log.AddRange(entries);
        _actions.Add(new WriteLog(null, entries));
        AdvanceCommit();
        BroadcastAppend(heartbeatIfBusy: false);
    }

    private void AdvanceCommit()
    {
        // The position that a majority, counting this replica's own log, has reached.
        Span<long> reached = stackalloc long[_peers.Length + 1];
        reached[0] = LastIndex;
        for (int i = 0; i < _peers.Length; i++)
        {
            reached[i + 1] = _matchIndex[i];
        }

        reached.Sort();
        long candidate = reached[reached.Length - _quorum];
        if (candidate <= CommitIndex)
        {
            return;
        }

        // Only an entry from this leader's own term may be committed by counting copies;
        // everything before it commits with it.
        if (TermAt(candidate) != Term && !_options.TestFaults.HasFlag(RaftTestFaults.CommitOldTermEntriesByCount))
        {
            return;
        }

        CommitIndex = candidate;
        _actions.Add(new Commit(candidate));
    }

    private void BroadcastAppend(bool heartbeatIfBusy)
    {
        for (int slot = 0; slot < _peers.Length; slot++)
        {
            SendAppend(slot, heartbeatIfBusy);
        }
    }

    /// <summary>
    /// Sends the follower its next batch, keeping at most one batch on its way at a
    /// time. While a batch is on its way, a heartbeat goes out empty, and a reply or
    /// proposal sends nothing. A batch with no answer for a full election timeout is
    /// treated as lost.
    /// </summary>
    private void SendAppend(int slot, bool heartbeatIfBusy)
    {
        long prev = _nextIndex[slot] - 1;
        bool batchOnItsWay = _batchInFlightTo[slot] != 0
            && _ticks - _batchSentAt[slot] < _options.ElectionTimeoutTicks;
        if (batchOnItsWay && !heartbeatIfBusy)
        {
            return;
        }

        long last = batchOnItsWay ? prev : Math.Min(LastIndex, prev + _options.MaxEntriesPerAppend);
        IReadOnlyList<RaftEntry> entries = last > prev
            ? _log.GetRange((int)prev, (int)(last - prev))
            : [];
        if (entries.Count > 0)
        {
            _batchInFlightTo[slot] = last;
            _batchSentAt[slot] = _ticks;
        }

        Send(new AppendRequest(Id, _peers[slot], Term, prev, TermAt(prev), entries, CommitIndex));
    }

    private void SetRole(RaftRole role, int? leaderId)
    {
        bool changed = role != Role || leaderId != LeaderId || Term != _announcedTerm;
        Role = role;
        LeaderId = leaderId;
        if (changed)
        {
            _announcedTerm = Term;
            _actions.Add(new RoleChanged(role, Term, leaderId));
        }
    }

    private void PersistVote() => _actions.Add(new SaveVote(Term, VotedFor));

    private void Send(RaftMessage message) => _actions.Add(new SendMessage(message));

    private void ResetElectionTimer()
    {
        _electionElapsed = 0;
        _electionTimeout = _options.ElectionTimeoutTicks + _random.Next(_options.ElectionTimeoutTicks);
    }

    private bool HeardFromLeaderRecently() =>
        Role == RaftRole.Leader
        || (LeaderId is not null && _ticksSinceLeaderContact < _options.ElectionTimeoutTicks);

    private bool InLease() => _options.CheckQuorum && HeardFromLeaderRecently();

    private bool QuorumRecentlyActive()
    {
        int active = 1;
        foreach (bool a in _recentlyActive)
        {
            if (a)
            {
                active++;
            }
        }

        return active >= _quorum;
    }

    private int CountVotes(bool granted)
    {
        int count = granted ? 1 : 0;
        foreach (bool? vote in _votes)
        {
            if (vote == granted)
            {
                count++;
            }
        }

        return count;
    }

    private bool IsUpToDate(long lastIndex, long lastTerm) =>
        lastTerm > LastTerm || (lastTerm == LastTerm && lastIndex >= LastIndex);

    private long TermAt(long index) => index == 0 ? 0 : _log[(int)(index - 1)].Term;

    private int PeerSlot(int id) => Array.IndexOf(_peers, id);

    private static void ValidateState(RaftOptions options, RaftDurableState state)
    {
        if (state.Term < 0)
        {
            throw new ArgumentException("Term cannot be negative.", nameof(state));
        }

        if (state.VotedFor is int voted && (!options.Members.Contains(voted) || state.Term == 0))
        {
            throw new ArgumentException("The saved vote is not for a member of a real term.", nameof(state));
        }

        long previousTerm = 0;
        for (int i = 0; i < state.Log.Count; i++)
        {
            RaftEntry entry = state.Log[i];
            if (entry.Index != i + 1)
            {
                throw new ArgumentException($"Log entry {i + 1} has position {entry.Index}.", nameof(state));
            }

            if (entry.Term < previousTerm || entry.Term > state.Term)
            {
                throw new ArgumentException($"Log entry {entry.Index} has an impossible term {entry.Term}.", nameof(state));
            }

            previousTerm = entry.Term;
        }

        if (state.KnownCommitted < 0 || state.KnownCommitted > state.Log.Count)
        {
            throw new ArgumentException("The known committed position is outside the log.", nameof(state));
        }
    }
}
