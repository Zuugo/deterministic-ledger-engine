using Ledger.Domain.Execution;
using Ledger.Domain.Log;
using Ledger.Domain.Rules;
using Ledger.Domain.Values;

namespace Ledger.Domain.Tests.Execution;

/// <summary>A test-only v2 that charges a 1% fee, used to prove upgrades switch at their log position.</summary>
internal sealed class FeeRuleSetV2 : IRuleSet
{
    public static readonly AccountId Fees = new("@fees");

    private readonly RuleSetV1 _v1 = new();

    public int Version => 2;

    public long IdWindowMs => _v1.IdWindowMs;

    public long MaxClockSkewMs => _v1.MaxClockSkewMs;

    public MidpointRounding Rounding => MidpointRounding.AwayFromZero;

    public RuleDecision EvaluateTransfer(TransferCommand transfer, IBalanceReader balances)
    {
        if (_v1.EvaluateTransfer(transfer, balances) is Reject reject)
        {
            return reject;
        }

        var fee = Money.FromDecimal(transfer.Amount.ToDecimal() * 0.01m, transfer.Amount.Currency, Rounding);
        var debit = transfer.Amount + fee;

        if (transfer.From != AccountId.World && balances.BalanceOf(transfer.From, debit.Currency) < debit)
        {
            return new Reject(RejectionCode.InsufficientFunds);
        }

        return new Approve(
        [
            new Posting(transfer.From, -debit),
            new Posting(transfer.To, transfer.Amount),
            new Posting(Fees, fee),
        ]);
    }
}
