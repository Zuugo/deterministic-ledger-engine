using Ledger.Domain.Execution;
using Ledger.Domain.Log;
using Ledger.Domain.Rules;
using Ledger.Domain.Values;

namespace Ledger.Domain.Tests.Execution;

public class DeterministicExecutorTests
{
    private static readonly Currency Usd = TestLog.Usd;
    private static readonly AccountId World = AccountId.World;
    private static readonly AccountId Alice = new("alice");
    private static readonly AccountId Bob = new("bob");

    private const long Day = 24 * 60 * 60 * 1000L;

    private readonly TestLog _log = new();
    private readonly DeterministicExecutor _executor = new(RuleSetRegistry.Default());

    [Fact]
    public void Transfers_move_money_and_all_balances_sum_to_zero()
    {
        Run(_log.Transfer("mint-1", World, Alice, 10_000));
        var outcome = Run(_log.Transfer("t1", Alice, Bob, 3_000));

        Assert.IsType<Succeeded>(outcome);
        Assert.Equal(7_000, Balance(Alice));
        Assert.Equal(3_000, Balance(Bob));
        Assert.Equal(-10_000, Balance(World));
        Assert.Equal(0, _executor.State.Balances().Sum(b => b.Balance.Minor));
    }

    [Fact]
    public void A_rejected_transfer_stays_rejected_when_retried_with_the_same_id()
    {
        var first = Run(_log.Transfer("t1", Alice, Bob, 500));
        Run(_log.Transfer("mint-1", World, Alice, 1_000));
        var retry = Run(_log.Transfer("t1", Alice, Bob, 500, createdAtMs: _log.Entries[0].TimestampMs));

        Assert.Equal(new Rejected(1, RejectionCode.InsufficientFunds), first);
        var duplicate = Assert.IsType<Duplicate>(retry);
        Assert.Equal(first, duplicate.Original);
        Assert.Equal(0, Balance(Bob));
    }

    [Fact]
    public void A_duplicate_returns_the_original_outcome_without_moving_money_again()
    {
        Run(_log.Transfer("mint-1", World, Alice, 10_000));
        var original = Run(_log.Transfer("t1", Alice, Bob, 3_000));
        var createdAt = ((TransferCommand)_log.Entries[1].Command).CreatedAtMs;
        _log.AdvanceMs(1_000);

        var retry = Run(_log.Transfer("t1", Alice, Bob, 3_000, createdAtMs: createdAt));

        Assert.Same(original, Assert.IsType<Duplicate>(retry).Original);
        Assert.Equal(7_000, Balance(Alice));
    }

    [Fact]
    public void Reusing_an_id_with_different_contents_is_a_conflict()
    {
        Run(_log.Transfer("mint-1", World, Alice, 10_000));
        Run(_log.Transfer("t1", Alice, Bob, 3_000));

        var reused = Run(_log.Transfer("t1", Alice, Bob, 9_000));

        Assert.Equal(new Rejected(3, RejectionCode.Conflict), reused);
        Assert.Equal(7_000, Balance(Alice));
    }

    [Fact]
    public void Requests_created_before_the_window_or_too_far_ahead_are_rejected()
    {
        var expired = Run(_log.Transfer("old", World, Alice, 100, createdAtMs: _log.NowMs - Day - 1));
        var future = Run(_log.Transfer("ahead", World, Alice, 100, createdAtMs: _log.NowMs + (5 * 60 * 1000) + 1));
        var withinSkew = Run(_log.Transfer("slightly-ahead", World, Alice, 100, createdAtMs: _log.NowMs + 1_000));

        Assert.Equal(new Rejected(1, RejectionCode.Expired), expired);
        Assert.Equal(new Rejected(2, RejectionCode.CreatedInFuture), future);
        Assert.IsType<Succeeded>(withinSkew);
    }

    [Fact]
    public void Ids_are_forgotten_after_the_window_and_late_retries_are_rejected_as_expired()
    {
        Run(_log.Transfer("mint-1", World, Alice, 10_000));
        var createdAt = _log.NowMs;
        _log.AdvanceMs(Day + 1);

        var lateRetry = Run(_log.Transfer("mint-1", World, Alice, 10_000, createdAtMs: createdAt));

        Assert.Equal(0, _executor.State.IdWindow.Count);
        Assert.Equal(new Rejected(2, RejectionCode.Expired), lateRetry);
        Assert.Equal(10_000, Balance(Alice));
    }

    [Fact]
    public void A_gap_in_the_log_halts_execution()
    {
        var skipped = new LogEntry(2, _log.NowMs, new UpgradeRulesCommand(1));

        Assert.Throws<ExecutionHaltedException>(() => _executor.Apply(skipped));
        Assert.Equal(0, _executor.State.LastPosition);
    }

    [Fact]
    public void A_timestamp_going_backwards_halts_execution()
    {
        Run(_log.Transfer("mint-1", World, Alice, 100));
        var backwards = new LogEntry(2, _log.NowMs - 1, new UpgradeRulesCommand(1));

        Assert.Throws<ExecutionHaltedException>(() => _executor.Apply(backwards));
    }

    [Fact]
    public void Overflowing_a_balance_is_rejected_not_wrapped()
    {
        Run(_log.Transfer("mint-1", World, Alice, long.MaxValue));

        var overflow = Run(_log.Transfer("mint-2", World, Alice, 1));

        Assert.Equal(new Rejected(2, RejectionCode.AmountOutOfRange), overflow);
        Assert.Equal(long.MaxValue, Balance(Alice));
    }

    [Fact]
    public void A_rule_upgrade_takes_effect_exactly_at_its_position()
    {
        var registry = new RuleSetRegistry([new RuleSetV1(), new FeeRuleSetV2()]);
        var executor = new DeterministicExecutor(registry);

        executor.Apply(_log.Transfer("mint-1", World, Alice, 100_000));
        executor.Apply(_log.Transfer("t1", Alice, Bob, 10_000));
        var upgrade = executor.Apply(_log.Append(new UpgradeRulesCommand(2)));
        executor.Apply(_log.Transfer("t2", Alice, Bob, 10_000));

        Assert.Equal(new RulesUpgraded(3, 1, 2), upgrade);
        Assert.Equal(100_000 - 10_000 - 10_100, executor.State.BalanceOf(Alice, Usd).Minor);
        Assert.Equal(100, executor.State.BalanceOf(FeeRuleSetV2.Fees, Usd).Minor);
    }

    [Fact]
    public void Replaying_the_same_log_reproduces_the_same_outcomes_and_state()
    {
        var registry = new RuleSetRegistry([new RuleSetV1(), new FeeRuleSetV2()]);
        _log.Transfer("mint-1", World, Alice, 100_000);
        _log.Transfer("t1", Alice, Bob, 10_000);
        _log.Transfer("t2", Bob, Alice, 50_000);
        _log.Append(new UpgradeRulesCommand(2));
        _log.Transfer("t3", Alice, Bob, 12_345);
        _log.Transfer("t1", Alice, Bob, 10_000, createdAtMs: _log.Entries[1].TimestampMs);

        var first = Replay(registry);
        var second = Replay(registry);

        Assert.Equal(first.Outcomes, second.Outcomes);
        Assert.Equal(first.Balances, second.Balances);
    }

    [Fact]
    public void An_upgrade_to_a_version_this_build_lacks_halts_instead_of_rejecting()
    {
        var unknown = _log.Append(new UpgradeRulesCommand(2));

        Assert.Throws<ExecutionHaltedException>(() => _executor.Apply(unknown));
        Assert.Equal(1, _executor.State.RuleVersion);
    }

    [Fact]
    public void An_upgrade_to_the_active_or_an_older_version_is_rejected()
    {
        var outcome = Run(_log.Append(new UpgradeRulesCommand(1)));

        Assert.Equal(new Rejected(1, RejectionCode.RuleVersionNotNewer), outcome);
    }

    [Fact]
    public void Balances_are_listed_in_ordinal_order_without_zero_balances()
    {
        Run(_log.Transfer("m1", World, new AccountId("b"), 100));
        Run(_log.Transfer("m2", World, new AccountId("B"), 100));
        Run(_log.Transfer("m3", World, new AccountId("a"), 100));
        Run(_log.Transfer("m4", World, new AccountId("_"), 100));
        Run(_log.Transfer("back", new AccountId("a"), World, 100));

        var accounts = _executor.State.Balances().Select(b => b.Account.Value);

        Assert.Equal(["@world", "B", "_", "b"], accounts);
    }

    private Outcome Run(LogEntry entry) => _executor.Apply(entry);

    private long Balance(AccountId account) => _executor.State.BalanceOf(account, Usd).Minor;

    private (List<string> Outcomes, List<string> Balances) Replay(RuleSetRegistry registry)
    {
        var executor = new DeterministicExecutor(registry);
        var outcomes = _log.Entries.Select(e => Describe(executor.Apply(e))).ToList();
        var balances = executor.State.Balances().Select(b => $"{b.Account}={b.Balance}").ToList();
        return (outcomes, balances);
    }

    private static string Describe(Outcome outcome) => outcome switch
    {
        Succeeded s => $"{s.Position}:ok:" + string.Join(",", s.Postings.Select(p => $"{p.Account}{p.Delta.Minor:+0;-0}")),
        Duplicate d => $"{d.Position}:dup-of:" + Describe(d.Original),
        _ => outcome.ToString(),
    };
}
