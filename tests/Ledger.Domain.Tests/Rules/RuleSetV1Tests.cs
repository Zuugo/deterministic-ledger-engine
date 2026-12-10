using Ledger.Domain.Execution;
using Ledger.Domain.Log;
using Ledger.Domain.Rules;
using Ledger.Domain.Values;

namespace Ledger.Domain.Tests.Rules;

public class RuleSetV1Tests
{
    private static readonly Currency Usd = new("USD", 2);
    private static readonly AccountId Alice = new("alice");
    private static readonly AccountId Bob = new("bob");

    private readonly RuleSetV1 _rules = new();

    [Fact]
    public void Approves_a_covered_transfer_with_balanced_postings()
    {
        var decision = _rules.EvaluateTransfer(Transfer(Alice, Bob, 3000), Balances((Alice, 5000)));

        var approve = Assert.IsType<Approve>(decision);
        Assert.Equal(
            [new Posting(Alice, new Money(-3000, Usd)), new Posting(Bob, new Money(3000, Usd))],
            approve.Postings);
    }

    [Fact]
    public void Rejects_a_transfer_the_balance_does_not_cover()
    {
        var decision = _rules.EvaluateTransfer(Transfer(Alice, Bob, 5001), Balances((Alice, 5000)));

        Assert.Equal(new Reject(RejectionCode.InsufficientFunds), decision);
    }

    [Fact]
    public void Lets_the_world_account_go_negative()
    {
        var decision = _rules.EvaluateTransfer(Transfer(AccountId.World, Alice, 10_000), Balances());

        Assert.IsType<Approve>(decision);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Rejects_non_positive_amounts(long minor)
    {
        Assert.Equal(new Reject(RejectionCode.InvalidAmount), _rules.EvaluateTransfer(Transfer(Alice, Bob, minor), Balances()));
    }

    [Fact]
    public void Rejects_transfers_to_the_same_account()
    {
        Assert.Equal(new Reject(RejectionCode.SameAccount), _rules.EvaluateTransfer(Transfer(Alice, Alice, 1), Balances()));
    }

    [Fact]
    public void Registry_requires_the_genesis_version_and_unique_versions()
    {
        Assert.Throws<ArgumentException>(() => new RuleSetRegistry([]));
        Assert.Throws<ArgumentException>(() => new RuleSetRegistry([new RuleSetV1(), new RuleSetV1()]));
    }

    private static TransferCommand Transfer(AccountId from, AccountId to, long minor) =>
        new(new TransactionId("t1"), from, to, new Money(minor, Usd), createdAtMs: 0);

    private static FakeBalances Balances(params (AccountId Account, long Minor)[] balances) => new(balances);

    private sealed class FakeBalances((AccountId Account, long Minor)[] balances) : IBalanceReader
    {
        public Money BalanceOf(AccountId account, Currency currency) =>
            new(balances.FirstOrDefault(b => b.Account == account).Minor, currency);
    }
}
