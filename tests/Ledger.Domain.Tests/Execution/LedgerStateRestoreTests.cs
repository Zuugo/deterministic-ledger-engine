using Ledger.Domain.Execution;
using Ledger.Domain.Log;
using Ledger.Domain.Rules;
using Ledger.Domain.Values;

namespace Ledger.Domain.Tests.Execution;

public class LedgerStateRestoreTests
{
    private static readonly AccountId World = AccountId.World;
    private static readonly AccountId Alice = new("alice");
    private static readonly AccountId Bob = new("bob");

    [Fact]
    public void A_restored_state_continues_exactly_like_the_original()
    {
        var log = new TestLog();
        var original = new DeterministicExecutor(RuleSetRegistry.Default());
        original.Apply(log.Transfer("mint-1", World, Alice, 10_000));
        original.Apply(log.Transfer("t1", Alice, Bob, 3_000));
        original.Apply(log.Transfer("t2", Bob, Alice, 9_000));

        var state = original.State;
        var restored = new DeterministicExecutor(
            RuleSetRegistry.Default(),
            LedgerState.Restore(state.LastPosition, state.LastTimestampMs, state.RuleVersion, state.Balances(), state.IdWindow.Entries()));

        log.AdvanceMs(1_000);
        var next = new[]
        {
            log.Transfer("t1", Alice, Bob, 3_000, createdAtMs: log.Entries[1].TimestampMs),
            log.Transfer("t3", Alice, Bob, 1_000),
        };

        foreach (var entry in next)
        {
            Assert.Equal(Describe(original.Apply(entry)), Describe(restored.Apply(entry)));
        }

        Assert.Equal(original.State.Balances(), restored.State.Balances());
        Assert.Equal(original.State.IdWindow.Count, restored.State.IdWindow.Count);
    }

    [Fact]
    public void Restore_rejects_the_same_balance_twice()
    {
        var usd = TestLog.Usd;

        Assert.Throws<ArgumentException>(() => LedgerState.Restore(
            1, 0, 1, [(Alice, new Money(1, usd)), (Alice, new Money(2, usd))], []));
    }

    [Fact]
    public void Only_successes_and_business_rejections_bind_a_transaction_id()
    {
        var log = new TestLog();
        var executor = new DeterministicExecutor(RuleSetRegistry.Default());

        var success = executor.Apply(log.Transfer("ok", World, Alice, 100));
        var insufficient = executor.Apply(log.Transfer("broke", Bob, Alice, 100));
        var expired = executor.Apply(log.Transfer("old", World, Alice, 100, createdAtMs: log.NowMs - (25 * 60 * 60 * 1000L)));
        var future = executor.Apply(log.Transfer("ahead", World, Alice, 100, createdAtMs: log.NowMs + (60 * 60 * 1000L)));
        var conflict = executor.Apply(log.Transfer("ok", World, Alice, 999));
        var duplicate = executor.Apply(log.Transfer("ok", World, Alice, 100, createdAtMs: log.Entries[0].TimestampMs));

        Assert.True(success.BindsTransactionId());
        Assert.True(insufficient.BindsTransactionId());
        Assert.False(expired.BindsTransactionId());
        Assert.False(future.BindsTransactionId());
        Assert.False(conflict.BindsTransactionId());
        Assert.False(duplicate.BindsTransactionId());

        // The executor remembers exactly the binding outcomes.
        Assert.True(executor.State.IdWindow.TryGet(new TransactionId("broke"), out _));
        Assert.False(executor.State.IdWindow.TryGet(new TransactionId("old"), out _));
        Assert.False(executor.State.IdWindow.TryGet(new TransactionId("ahead"), out _));
    }

    private static string Describe(Outcome outcome) => outcome switch
    {
        Succeeded s => $"{s.Position}:ok:" + string.Join(",", s.Postings.Select(p => $"{p.Account}{p.Delta.Minor:+0;-0}")),
        Duplicate d => $"{d.Position}:dup-of:" + Describe(d.Original),
        _ => outcome.ToString(),
    };
}
