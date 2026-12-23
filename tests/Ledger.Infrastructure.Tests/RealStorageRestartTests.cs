using Ledger.Application.Engine;
using Ledger.Domain.Execution;
using Ledger.Domain.Log;
using Ledger.Domain.Rules;
using Ledger.Domain.Values;
using Ledger.Infrastructure.InputLog;
using Ledger.Infrastructure.Outcomes;
using Ledger.Infrastructure.Snapshots;
using Ledger.Infrastructure.Time;

namespace Ledger.Infrastructure.Tests;

public class RealStorageRestartTests : IDisposable
{
    private static readonly Currency Usd = new("USD", 2);
    private static readonly AccountId World = AccountId.World;
    private static readonly AccountId Alice = new("alice");
    private static readonly AccountId Bob = new("bob");

    private readonly TempDirectory _temp = new();
    private readonly long _createdAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    [Fact]
    public async Task The_engine_comes_back_after_a_restart_with_the_same_state()
    {
        var options = new EngineOptions { SnapshotInterval = 3 };
        await using (var run = Open(options))
        {
            await run.Engine.SubmitAsync(Transfer("mint-1", World, Alice, 10_000));
            await run.Engine.SubmitAsync(Transfer("mint-2", World, Bob, 5_000));
            await run.Engine.SubmitAsync(Transfer("t1", Alice, Bob, 3_000));
            await run.Engine.SubmitAsync(Transfer("t2", Bob, Alice, 99_000));
            await run.Engine.SubmitAsync(Transfer("t3", Bob, Alice, 1_000));
        }

        Assert.Single(Directory.GetFiles(_temp.Sub("snapshots"), "*.snap"));

        await using var restarted = Open(options);
        var balances = restarted.Engine.Balances;

        Assert.Equal(5, balances.Position);
        Assert.Equal(8_000, balances.BalanceOf(Alice, Usd).Minor);
        Assert.Equal(7_000, balances.BalanceOf(Bob, Usd).Minor);
        Assert.IsType<Succeeded>(OutcomeOf(restarted.Engine.GetStatus(new TransactionId("t1"))));
        Assert.Equal(new Rejected(4, RejectionCode.InsufficientFunds), OutcomeOf(restarted.Engine.GetStatus(new TransactionId("t2"))));

        // The ID window survived too: a retry from before the restart is still caught.
        var retry = await restarted.Engine.SubmitAsync(Transfer("t3", Bob, Alice, 1_000));
        Assert.IsType<Duplicate>(OutcomeOf(retry));
        Assert.Equal(7_000, restarted.Engine.Balances.BalanceOf(Bob, Usd).Minor);
    }

    [Fact]
    public async Task A_torn_write_at_the_end_is_cut_off_on_restart()
    {
        await using (var run = Open(new EngineOptions()))
        {
            await run.Engine.SubmitAsync(Transfer("mint-1", World, Alice, 10_000));
            await run.Engine.SubmitAsync(Transfer("t1", Alice, Bob, 3_000));
        }

        // The power went out while the next block was being written.
        var segment = Assert.Single(Directory.GetFiles(_temp.Sub("log"), "*.seg"));
        using (var stream = new FileStream(segment, FileMode.Append))
        {
            stream.Write([.. "LBLK"u8, 1, 1, 1, 0, 0, 0, 200, 0, 0, 0, 7, 7, 7]);
        }

        await using var restarted = Open(new EngineOptions());
        var next = await restarted.Engine.SubmitAsync(Transfer("t2", Alice, Bob, 1_000));

        Assert.Equal(3, OutcomeOf(next).Position);
        Assert.Equal(6_000, restarted.Engine.Balances.BalanceOf(Alice, Usd).Minor);
    }

    [Fact]
    public async Task A_deleted_outcome_store_is_rebuilt_from_the_log()
    {
        var options = new EngineOptions { SnapshotInterval = 2 };
        await using (var run = Open(options))
        {
            await run.Engine.SubmitAsync(Transfer("mint-1", World, Alice, 10_000));
            await run.Engine.SubmitAsync(Transfer("t1", Alice, Bob, 3_000));
            await run.Engine.SubmitAsync(Transfer("t2", Alice, Bob, 1_000));
        }

        foreach (var file in Directory.GetFiles(_temp.Path, "outcomes.db*"))
        {
            File.Delete(file);
        }

        await using var restarted = Open(options);

        Assert.IsType<Succeeded>(OutcomeOf(restarted.Engine.GetStatus(new TransactionId("t1"))));
        Assert.Equal(6_000, restarted.Engine.Balances.BalanceOf(Alice, Usd).Minor);
    }

    public void Dispose() => _temp.Dispose();

    private Run Open(EngineOptions options)
    {
        var log = new FileInputLog(_temp.Sub("log"));
        var snapshots = new FileSnapshotStore(_temp.Sub("snapshots"));
        var outcomes = new SqliteOutcomeStore(_temp.Sub("outcomes.db"));
        var engine = new LedgerEngine(log, snapshots, outcomes, new SystemClock(), RuleSetRegistry.Default(), options);
        engine.Start();
        return new Run(engine, log, outcomes);
    }

    private TransferCommand Transfer(string id, AccountId from, AccountId to, long minor) =>
        new(new TransactionId(id), from, to, new Money(minor, Usd), _createdAtMs);

    private static Outcome OutcomeOf(RequestStatus status) => Assert.IsType<RequestStatus.Completed>(status).Outcome;

    private sealed record Run(LedgerEngine Engine, FileInputLog Log, SqliteOutcomeStore Outcomes) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Log.Dispose();
            Outcomes.Dispose();
        }
    }
}
