using System.Collections.Concurrent;
using Ledger.Application.Engine;
using Ledger.Application.Tests.Fakes;
using Ledger.Domain.Log;
using Ledger.Domain.Rules;
using Ledger.Domain.Values;

namespace Ledger.Application.Tests;

public class BalanceReadTests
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
    public async Task Reads_only_see_state_that_is_on_disk()
    {
        _log.AppendGate = new SemaphoreSlim(0);
        await using var engine = Started(new EngineOptions { ReplyTimeout = TimeSpan.FromMilliseconds(200) });
        try
        {
            await engine.SubmitAsync(Transfer("mint-1", World, Alice, 100));

            Assert.Equal(0, engine.Balances.Position);
            Assert.Equal(0, engine.Balances.BalanceOf(Alice, Usd).Minor);
        }
        finally
        {
            _log.AppendGate.Release(100);
        }

        await Eventually(() => engine.Balances.Position == 1);
        Assert.Equal(100, engine.Balances.BalanceOf(Alice, Usd).Minor);
    }

    [Fact]
    public async Task A_client_told_succeeded_always_sees_its_transfer()
    {
        await using var engine = Started();

        for (var i = 1; i <= 50; i++)
        {
            var result = await engine.SubmitAsync(Transfer($"mint-{i}", World, Alice, 1));

            Assert.IsType<RequestStatus.Completed>(result);
            Assert.Equal(i, engine.Balances.BalanceOf(Alice, Usd).Minor);
        }
    }

    [Fact]
    public async Task A_view_never_changes_once_read()
    {
        await using var engine = Started();
        var before = engine.Balances;

        await engine.SubmitAsync(Transfer("mint-1", World, Alice, 100));

        Assert.Equal(0, before.Position);
        Assert.Equal(0, before.BalanceOf(Alice, Usd).Minor);
        Assert.Equal(100, engine.Balances.BalanceOf(Alice, Usd).Minor);
    }

    [Fact]
    public async Task Reads_never_see_half_a_transfer()
    {
        _log.AppendDelay = TimeSpan.FromMilliseconds(1);
        await using var engine = Started(new EngineOptions { MaxBlockSize = 8 });
        await engine.SubmitAsync(Transfer("mint-1", World, Alice, 1_000));

        using var done = new CancellationTokenSource();
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var positionsSeen = new ConcurrentDictionary<long, bool>();
        var tornReads = 0;
        var reader = Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
            {
                var view = engine.Balances;
                var total = view.BalanceOf(Alice, Usd).Minor + view.BalanceOf(Bob, Usd).Minor;
                if (total != 1_000 || view.All().Sum(b => b.Balance.Minor) != 0)
                {
                    tornReads++;
                }

                positionsSeen.TryAdd(view.Position, true);
                firstRead.TrySetResult();
            }
        });

        await firstRead.Task;

        // Keep publishing until the reader has caught the balances part-way through a
        // round, so the check means something even on a busy machine.
        var sawMidway = false;
        for (var round = 0; round < 20 && !sawMidway; round++)
        {
            var before = engine.Balances.Position;
            await Task.WhenAll(Enumerable.Range(1, 300).Select(i => engine.SubmitAsync(
                i % 2 == 0 ? Transfer($"r{round}-t{i}", Alice, Bob, 1) : Transfer($"r{round}-t{i}", Bob, Alice, 1))));
            var after = engine.Balances.Position;
            sawMidway = positionsSeen.Keys.Any(position => position > before && position < after);
        }

        await done.CancelAsync();
        await reader;

        Assert.Equal(0, tornReads);
        Assert.True(sawMidway, "The reader should have read the balances part-way through publishing.");
    }

    [Fact]
    public async Task A_restart_rebuilds_the_view_from_the_log()
    {
        await using (var first = Started())
        {
            await first.SubmitAsync(Transfer("mint-1", World, Alice, 100));
        }

        await using var second = Started();

        Assert.Equal(1, second.Balances.Position);
        Assert.Equal(100, second.Balances.BalanceOf(Alice, Usd).Minor);
    }

    private LedgerEngine Started(EngineOptions? options = null)
    {
        var engine = new LedgerEngine(_log, _snapshots, _outcomes, _clock, RuleSetRegistry.Default(), options);
        engine.Start();
        return engine;
    }

    private TransferCommand Transfer(string id, AccountId from, AccountId to, long minor) =>
        new(new TransactionId(id), from, to, new Money(minor, Usd), _clock.NowMs);

    private static async Task Eventually(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
        {
            await Task.Delay(25);
        }

        Assert.True(condition());
    }
}
