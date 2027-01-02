using System.Collections.Concurrent;
using System.Threading.Channels;
using Ledger.Application.Ports;
using Ledger.Application.Reads;
using Ledger.Application.Snapshots;
using Ledger.Domain.Execution;
using Ledger.Domain.Log;
using Ledger.Domain.Rules;
using Ledger.Domain.Values;

namespace Ledger.Application.Engine;

/// <summary>
/// Runs the pipeline: sequencer → input log → executor → replies.
/// <list type="bullet">
/// <item>The writer loop groups requests into blocks, gives each entry its position and the block's
/// timestamp, and appends the block to the log with one durable write.</item>
/// <item>The executor loop is the only owner of the deterministic executor. It may run a block
/// while the block is still being written.</item>
/// <item>The publisher loop releases the balance view, outcomes, replies and snapshots only once their block is durable.</item>
/// </list>
/// If a write fails or execution halts, the engine stops; restarting recovers from the log.
/// </summary>
public sealed class LedgerEngine : IAsyncDisposable
{
    private readonly IInputLog _log;
    private readonly ISnapshotStore _snapshots;
    private readonly IOutcomeStore _outcomes;
    private readonly IClock _clock;
    private readonly RuleSetRegistry _ruleSets;
    private readonly EngineOptions _options;

    private readonly Channel<Request> _requests;
    private readonly Channel<Block> _toExecute = Channel.CreateUnbounded<Block>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Channel<Block> _toPublish = Channel.CreateUnbounded<Block>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    private readonly ConcurrentDictionary<TransactionId, Request> _inFlight = new();
    private readonly ConcurrentDictionary<Request, byte> _outstanding = new();
    private readonly Lock _faultLock = new();

    private DeterministicExecutor? _executor;
    private BalanceView? _balances;
    private Task _loops = Task.CompletedTask;
    private Task _snapshotSave = Task.CompletedTask;
    private EngineFaultedException? _fault;
    private long _nextPosition;
    private long _lastTimestampMs;
    private int _started;

    private const int ReplayRecordBatchSize = 1_000;

    public LedgerEngine(
        IInputLog log,
        ISnapshotStore snapshots,
        IOutcomeStore outcomes,
        IClock clock,
        RuleSetRegistry ruleSets,
        EngineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(outcomes);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(ruleSets);

        _options = options ?? new EngineOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.ReplyTimeout, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxBlockSize, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.SnapshotInterval, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.QueueCapacity, 1, nameof(options));

        _log = log;
        _snapshots = snapshots;
        _outcomes = outcomes;
        _clock = clock;
        _ruleSets = ruleSets;
        _requests = Channel.CreateBounded<Request>(
            new BoundedChannelOptions(_options.QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    }

    /// <summary>
    /// Balances as of the last durable position. Read several accounts from the same
    /// view to get a consistent picture; a newer view replaces it as blocks become durable.
    /// </summary>
    public BalanceView Balances =>
        Volatile.Read(ref _balances) ?? throw new InvalidOperationException("Start the engine before reading balances.");

    /// <summary>Why the engine stopped, or null while it is healthy.</summary>
    public EngineFaultedException? Fault => Volatile.Read(ref _fault);

    /// <summary>The last snapshot save failure, if any. Snapshots are derived, so a failed save does not stop the engine.</summary>
    public Exception? LastSnapshotError { get; private set; }

    /// <summary>Recovers from the newest snapshot that matches the log, replays the rest of the log, then starts accepting requests.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            throw new InvalidOperationException("The engine has already been started.");
        }

        var state = RestoreFromSnapshot();
        _executor = new DeterministicExecutor(_ruleSets, state);

        var bindings = new List<OutcomeBinding>();
        foreach (var entry in _log.ReadFrom(state.LastPosition + 1))
        {
            AddIfBound(bindings, entry, _executor.Apply(entry));
            if (entry.Position % ReplayRecordBatchSize == 0)
            {
                _outcomes.Record(entry.Position, bindings);
                bindings.Clear();
            }
        }

        if (_executor.State.LastPosition > _outcomes.RecordedThrough)
        {
            _outcomes.Record(_executor.State.LastPosition, bindings);
        }

        // Everything replayed came from the log, so all of it is durable.
        Volatile.Write(ref _balances, BalanceView.Of(_executor.State));
        _nextPosition = _executor.State.LastPosition + 1;
        _lastTimestampMs = _executor.State.LastTimestampMs;
        _loops = Task.WhenAll(Task.Run(WriteLoopAsync), Task.Run(ExecuteLoopAsync), Task.Run(PublishLoopAsync));
    }

    /// <summary>
    /// Submits a command and waits up to the reply timeout. Returns Completed with the outcome,
    /// or Accepted / Pending if it is not ready yet; the client then checks by transaction ID.
    /// </summary>
    public async Task<RequestStatus> SubmitAsync(Command command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        EnsureRunning();

        var request = new Request(command);
        _outstanding.TryAdd(request, 0);
        if (command is TransferCommand transfer)
        {
            _inFlight.TryAdd(transfer.TransactionId, request);
        }

        try
        {
            await _requests.Writer.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            Forget(request);
            EnsureRunning();
            throw new InvalidOperationException("The engine is no longer accepting requests.");
        }
        catch (OperationCanceledException)
        {
            Forget(request);
            throw;
        }

        try
        {
            var outcome = await request.Reply.Task.WaitAsync(_options.ReplyTimeout, cancellationToken).ConfigureAwait(false);
            return new RequestStatus.Completed(outcome);
        }
        catch (TimeoutException)
        {
            return request.Status();
        }
    }

    /// <summary>What is known about a transaction ID right now.</summary>
    public RequestStatus GetStatus(TransactionId transactionId)
    {
        ArgumentNullException.ThrowIfNull(transactionId);

        // In-flight first: the publisher records the outcome before it forgets the request,
        // so one of the two lookups always answers.
        if (_inFlight.TryGetValue(transactionId, out var request))
        {
            return request.Status();
        }

        return _outcomes.TryGet(transactionId, out var outcome)
            ? new RequestStatus.Completed(outcome)
            : new RequestStatus.NotFound();
    }

    /// <summary>Stops accepting requests, finishes the ones already queued, and waits for any snapshot save.</summary>
    public async ValueTask DisposeAsync()
    {
        _requests.Writer.TryComplete();
        await _loops.ConfigureAwait(false);
        await _snapshotSave.ConfigureAwait(false);
    }

    private LedgerState RestoreFromSnapshot()
    {
        foreach (var snapshot in _snapshots.ValidSnapshotsNewestFirst())
        {
            // A snapshot is derived output. Skip it if it disagrees with the log, if this build lacks
            // its rule set, or if the outcome store is behind it: replay starts after the snapshot,
            // so outcomes the store lost before that point would never be recorded again.
            if (_ruleSets.TryGet(snapshot.RuleVersion, out _)
                && snapshot.Position <= _outcomes.RecordedThrough
                && _log.ChainHashAt(snapshot.Position) == snapshot.LogHash)
            {
                return snapshot.ToState();
            }
        }

        return LedgerState.Genesis();
    }

    private async Task WriteLoopAsync()
    {
        var reader = _requests.Reader;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                if (Fault is not null)
                {
                    return;
                }

                Block? block = null;
                try
                {
                    var requests = new List<Request>();
                    while (requests.Count < _options.MaxBlockSize && reader.TryRead(out var request))
                    {
                        requests.Add(request);
                    }

                    if (requests.Count == 0)
                    {
                        continue;
                    }

                    // One timestamp per block, never earlier than the last one, even if the clock goes back.
                    _lastTimestampMs = Math.Max(_clock.UtcNowMs(), _lastTimestampMs);
                    var entries = new LogEntry[requests.Count];
                    for (var i = 0; i < entries.Length; i++)
                    {
                        entries[i] = new LogEntry(_nextPosition++, _lastTimestampMs, requests[i].Command);
                    }

                    block = new Block(entries, requests);
                    _toExecute.Writer.TryWrite(block);
                    // Term 0: a single replica writing without replication, until Raft drives the log.
                    _log.Append(term: 0, entries);

                    for (var i = 0; i < entries.Length; i++)
                    {
                        requests[i].MarkDurable(entries[i].Position);
                    }

                    block.Durable.TrySetResult();
                }
                catch (Exception exception)
                {
                    var fault = new EngineFaultedException(
                        "Writing to the input log failed. The engine has stopped and must recover from the log.", exception);
                    block?.Durable.TrySetException(fault);
                    Fail(fault);
                    return;
                }
            }
        }
        finally
        {
            _toExecute.Writer.TryComplete();
        }
    }

    private async Task ExecuteLoopAsync()
    {
        try
        {
            await foreach (var block in _toExecute.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (Fault is not null)
                {
                    return;
                }

                for (var i = 0; i < block.Entries.Count; i++)
                {
                    block.Outcomes[i] = _executor!.Apply(block.Entries[i]);

                    // Captured between two entries, so it is the state at exactly this position.
                    if (block.Entries[i].Position % _options.SnapshotInterval == 0)
                    {
                        block.Capture = StateCapture.Of(_executor.State);
                    }
                }

                _toPublish.Writer.TryWrite(block);
            }
        }
        catch (Exception exception)
        {
            Fail(new EngineFaultedException("Execution halted. The engine has stopped and must recover from the log.", exception));
        }
        finally
        {
            _toPublish.Writer.TryComplete();
        }
    }

    private async Task PublishLoopAsync()
    {
        try
        {
            await foreach (var block in _toPublish.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                // Nothing derived from a block is released until the block is on disk.
                await block.Durable.Task.ConfigureAwait(false);

                // Swap in the new view before replying, so a client told "succeeded" always sees its transfer.
                Volatile.Write(ref _balances, _balances!.With(block.Entries[^1].Position, block.Outcomes));

                // One outcome store write per block, before any reply.
                var bindings = new List<OutcomeBinding>();
                for (var i = 0; i < block.Entries.Count; i++)
                {
                    AddIfBound(bindings, block.Entries[i], block.Outcomes[i]);
                }

                _outcomes.Record(block.Entries[^1].Position, bindings);

                for (var i = 0; i < block.Entries.Count; i++)
                {
                    block.Requests[i].Reply.TrySetResult(block.Outcomes[i]);
                    Forget(block.Requests[i]);
                }

                if (block.Capture is { } capture)
                {
                    StartSnapshotSave(capture);
                }
            }
        }
        catch (EngineFaultedException)
        {
            // The writer has already stopped the engine.
        }
        catch (Exception exception)
        {
            Fail(new EngineFaultedException("Publishing outcomes failed. The engine has stopped and must recover from the log.", exception));
        }
    }

    private void StartSnapshotSave(StateCapture capture)
    {
        // One save at a time; if one is still running, the next interval will try again.
        if (!_snapshotSave.IsCompleted)
        {
            return;
        }

        _snapshotSave = Task.Run(() =>
        {
            try
            {
                var hash = _log.ChainHashAt(capture.Position)
                    ?? throw new InvalidOperationException($"The log has no hash for durable position {capture.Position}.");
                _snapshots.Save(capture.ToSnapshot(hash));
                LastSnapshotError = null;
            }
            catch (Exception exception)
            {
                LastSnapshotError = exception;
            }
        });
    }

    private static void AddIfBound(List<OutcomeBinding> bindings, LogEntry entry, Outcome outcome)
    {
        if (entry.Command is TransferCommand transfer && outcome.BindsTransactionId())
        {
            bindings.Add(new OutcomeBinding(transfer.TransactionId, outcome));
        }
    }

    private void Forget(Request request)
    {
        _outstanding.TryRemove(request, out _);
        if (request.Command is TransferCommand transfer)
        {
            _inFlight.TryRemove(new KeyValuePair<TransactionId, Request>(transfer.TransactionId, request));
        }
    }

    private void Fail(EngineFaultedException fault)
    {
        lock (_faultLock)
        {
            if (_fault is not null)
            {
                return;
            }

            Volatile.Write(ref _fault, fault);
        }

        _requests.Writer.TryComplete();
        foreach (var request in _outstanding.Keys)
        {
            request.Reply.TrySetException(fault);
        }
    }

    private void EnsureRunning()
    {
        if (Volatile.Read(ref _started) == 0)
        {
            throw new InvalidOperationException("Start the engine before submitting requests.");
        }

        if (Fault is { } fault)
        {
            throw new EngineFaultedException("The engine has stopped after a failure and must be restarted.", fault);
        }
    }

    private sealed class Request(Command command)
    {
        private long _durablePosition;

        public Command Command { get; } = command;

        public TaskCompletionSource<Outcome> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void MarkDurable(long position) => Volatile.Write(ref _durablePosition, position);

        public RequestStatus Status()
        {
            if (Reply.Task.IsCompletedSuccessfully)
            {
                return new RequestStatus.Completed(Reply.Task.Result);
            }

            var position = Volatile.Read(ref _durablePosition);
            return position > 0 ? new RequestStatus.Accepted(position) : new RequestStatus.Pending();
        }
    }

    private sealed class Block(IReadOnlyList<LogEntry> entries, IReadOnlyList<Request> requests)
    {
        public IReadOnlyList<LogEntry> Entries { get; } = entries;

        public IReadOnlyList<Request> Requests { get; } = requests;

        public TaskCompletionSource Durable { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Outcome[] Outcomes { get; } = new Outcome[entries.Count];

        public StateCapture? Capture { get; set; }
    }

    private sealed record StateCapture(
        long Position,
        long TimestampMs,
        int RuleVersion,
        IReadOnlyList<SnapshotBalance> Balances,
        IReadOnlyList<IdWindow.Entry> IdWindow)
    {
        public static StateCapture Of(LedgerState state) =>
            new(
                state.LastPosition,
                state.LastTimestampMs,
                state.RuleVersion,
                [.. state.Balances().Select(b => new SnapshotBalance(b.Account, b.Balance))],
                state.IdWindow.Entries());

        public LedgerSnapshot ToSnapshot(string logHash) =>
            new(Position, TimestampMs, RuleVersion, logHash, Balances, IdWindow);
    }
}
