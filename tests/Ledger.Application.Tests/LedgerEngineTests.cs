using Ledger.Application.Engine;
using Ledger.Application.Snapshots;
using Ledger.Application.Tests.Fakes;
using Ledger.Domain.Execution;
using Ledger.Domain.Log;
using Ledger.Domain.Rules;
using Ledger.Domain.Values;

namespace Ledger.Application.Tests;

public class LedgerEngineTests
{
    private static readonly Currency Usd = new("USD", 2);
    private static readonly AccountId World = AccountId.World;
    private static readonly AccountId Alice = new("alice");
    private static readonly AccountId Bob = new("bob");

    private readonly InMemoryInputLog _log = new();
    private readonly InMemorySnapshotStore _snapshots = new();
    private readonly InMemoryOutcomeStore _outcomes = new();
    private readonly FakeClock _clock = new();

    [Fact]
    public async Task Submitted_transfers_are_logged_in_order_and_complete_with_their_outcome()
    {
        await using var engine = Started();

        var mint = await engine.SubmitAsync(Transfer("mint-1", World, Alice, 10_000));
        var pay = await engine.SubmitAsync(Transfer("t1", Alice, Bob, 3_000));

        Assert.IsType<Succeeded>(OutcomeOf(mint));
        Assert.IsType<Succeeded>(OutcomeOf(pay));
        Assert.Equal([1L, 2L], _log.Entries.Select(e => e.Position));
        Assert.IsType<Succeeded>(OutcomeOf(engine.GetStatus(new TransactionId("t1"))));
    }

    [Fact]
    public async Task Many_concurrent_requests_get_gapless_positions()
    {
        await using var engine = Started(new EngineOptions { MaxBlockSize = 16 });

        var results = await Task.WhenAll(
            Enumerable.Range(1, 500).Select(i => engine.SubmitAsync(Transfer($"mint-{i}", World, Alice, 1))));

        Assert.All(results, r => Assert.IsType<Succeeded>(OutcomeOf(r)));
        Assert.Equal(Enumerable.Range(1, 500).Select(i => (long)i), _log.Entries.Select(e => e.Position));
    }

    [Fact]
    public async Task A_retry_gets_the_original_outcome()
    {
        await using var engine = Started();
        var mint = Transfer("mint-1", World, Alice, 10_000);

        var first = await engine.SubmitAsync(mint);
        var retry = await engine.SubmitAsync(mint);

        var duplicate = Assert.IsType<Duplicate>(OutcomeOf(retry));
        Assert.Same(OutcomeOf(first), duplicate.Original);
    }

    [Fact]
    public async Task A_slow_disk_gives_pending_and_nothing_is_published_before_the_write()
    {
        _log.AppendGate = new SemaphoreSlim(0);
        await using var engine = Started(new EngineOptions { ReplyTimeout = TimeSpan.FromMilliseconds(200) });
        var id = new TransactionId("mint-1");
        try
        {
            var result = await engine.SubmitAsync(Transfer("mint-1", World, Alice, 100));

            Assert.IsType<RequestStatus.Pending>(result);
            Assert.IsType<RequestStatus.Pending>(engine.GetStatus(id));
            Assert.False(_outcomes.TryGet(id, out _));
        }
        finally
        {
            _log.AppendGate.Release(100);
        }

        await Eventually(() => engine.GetStatus(id) is RequestStatus.Completed);
    }

    [Fact]
    public async Task A_durable_request_whose_outcome_is_not_published_yet_is_accepted_at_its_position()
    {
        _outcomes.RecordGate = new SemaphoreSlim(0);
        await using var engine = Started(new EngineOptions { ReplyTimeout = TimeSpan.FromMilliseconds(200) });
        try
        {
            var result = await engine.SubmitAsync(Transfer("mint-1", World, Alice, 100));

            Assert.Equal(new RequestStatus.Accepted(1), result);
        }
        finally
        {
            _outcomes.RecordGate.Release(100);
        }

        await Eventually(() => engine.GetStatus(new TransactionId("mint-1")) is RequestStatus.Completed);
    }

    [Fact]
    public async Task A_failed_write_stops_the_engine_and_a_restart_recovers_from_the_log()
    {
        await using (var engine = Started())
        {
            await engine.SubmitAsync(Transfer("mint-1", World, Alice, 1_000));
            _log.FailNextAppend = true;

            await Assert.ThrowsAsync<EngineFaultedException>(() => engine.SubmitAsync(Transfer("t1", Alice, Bob, 400)));
            await Assert.ThrowsAsync<EngineFaultedException>(() => engine.SubmitAsync(Transfer("t2", Alice, Bob, 400)));
            Assert.NotNull(engine.Fault);
        }

        // t1 may have been executed ahead, but it was never published.
        Assert.False(_outcomes.TryGet(new TransactionId("t1"), out _));
        Assert.Single(_log.Entries);

        await using var restarted = Started();
        var retry = await restarted.SubmitAsync(Transfer("t1", Alice, Bob, 400));

        Assert.IsType<Succeeded>(OutcomeOf(retry));
        Assert.Equal([1L, 2L], _log.Entries.Select(e => e.Position));
    }

    [Fact]
    public async Task A_restart_replays_the_log_and_continues_numbering()
    {
        await using (var first = Started())
        {
            await first.SubmitAsync(Transfer("mint-1", World, Alice, 10_000));
        }

        await using var second = Started();
        var pay = await second.SubmitAsync(Transfer("t1", Alice, Bob, 3_000));

        Assert.IsType<Succeeded>(OutcomeOf(pay));
        Assert.Equal([1L, 2L], _log.Entries.Select(e => e.Position));
    }

    [Fact]
    public async Task Snapshots_are_saved_with_the_log_hash_and_recovery_replays_only_what_follows()
    {
        var options = new EngineOptions { SnapshotInterval = 2 };
        await using (var first = Started(options))
        {
            await first.SubmitAsync(Transfer("mint-1", World, Alice, 10_000));
            await first.SubmitAsync(Transfer("mint-2", World, Bob, 5_000));
            await first.SubmitAsync(Transfer("t1", Alice, Bob, 3_000));
        }

        var snapshot = Assert.Single(_snapshots.Saved);
        Assert.Equal(2, snapshot.Position);
        Assert.Equal("hash-2", snapshot.LogHash);

        await using var second = Started(options);
        Assert.Equal(3, _log.ReadFromCalls[^1]);

        // Bob has 5,000 from before the snapshot plus 3,000 replayed after it.
        var pay = await second.SubmitAsync(Transfer("t2", Bob, Alice, 8_000));
        Assert.IsType<Succeeded>(OutcomeOf(pay));
    }

    [Fact]
    public async Task A_snapshot_that_does_not_match_the_log_is_ignored()
    {
        _log.Append(0, [new LogEntry(1, _clock.NowMs, Transfer("mint-1", World, Alice, 100))]);
        _snapshots.Save(new LedgerSnapshot(
            1, _clock.NowMs, 1, "not-this-log", [new SnapshotBalance(Alice, new Money(999_999, Usd))], []));

        await using var engine = Started();
        var pay = await engine.SubmitAsync(Transfer("t1", Alice, Bob, 500));

        Assert.Equal(1, _log.ReadFromCalls[^1]);
        Assert.Equal(new Rejected(2, RejectionCode.InsufficientFunds), OutcomeOf(pay));
    }

    [Fact]
    public async Task A_snapshot_ahead_of_the_outcome_store_is_skipped_and_the_store_is_rebuilt()
    {
        var options = new EngineOptions { SnapshotInterval = 2 };
        await using (var first = Started(options))
        {
            await first.SubmitAsync(Transfer("mint-1", World, Alice, 10_000));
            await first.SubmitAsync(Transfer("mint-2", World, Bob, 5_000));
            await first.SubmitAsync(Transfer("t1", Alice, Bob, 3_000));
        }

        // The outcome store has lost everything, so the snapshot at position 2 is ahead of it.
        var emptyStore = new InMemoryOutcomeStore();
        await using var second = new LedgerEngine(_log, _snapshots, emptyStore, _clock, RuleSetRegistry.Default(), options);
        second.Start();

        Assert.Equal(1, _log.ReadFromCalls[^1]);
        Assert.Equal(3, emptyStore.RecordedThrough);
        Assert.IsType<Succeeded>(OutcomeOf(second.GetStatus(new TransactionId("mint-1"))));
    }

    [Fact]
    public async Task Block_timestamps_never_go_backwards()
    {
        await using var engine = Started();

        _clock.NowMs = 1_765_000_060_000;
        await engine.SubmitAsync(Transfer("mint-1", World, Alice, 100));
        _clock.NowMs = 1_765_000_000_000;
        await engine.SubmitAsync(Transfer("mint-2", World, Alice, 100));

        Assert.Equal([1_765_000_060_000L, 1_765_000_060_000L], _log.Entries.Select(e => e.TimestampMs));
    }

    [Fact]
    public async Task Requests_need_a_started_engine()
    {
        await using var engine = New();

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.SubmitAsync(Transfer("t1", World, Alice, 1)));
    }

    private LedgerEngine New(EngineOptions? options = null) =>
        new(_log, _snapshots, _outcomes, _clock, RuleSetRegistry.Default(), options);

    private LedgerEngine Started(EngineOptions? options = null)
    {
        var engine = New(options);
        engine.Start();
        return engine;
    }

    private TransferCommand Transfer(string id, AccountId from, AccountId to, long minor) =>
        new(new TransactionId(id), from, to, new Money(minor, Usd), _clock.NowMs);

    private static Outcome OutcomeOf(RequestStatus status) => Assert.IsType<RequestStatus.Completed>(status).Outcome;

    private static async Task Eventually(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
        {
            await Task.Delay(25);
        }

        Assert.True(condition());
    }
}
