using Ledger.Domain.Execution;
using Ledger.Domain.Log;
using Ledger.Domain.Values;

namespace Ledger.Domain.Rules;

/// <summary>
/// Plain transfers with no fees. Only <see cref="AccountId.World"/> may go
/// negative, so money enters and leaves through it and all balances sum to zero.
/// </summary>
public sealed class RuleSetV1 : IRuleSet
{
    public int Version => 1;

    public long IdWindowMs => 24 * 60 * 60 * 1000L;

    public long MaxClockSkewMs => 5 * 60 * 1000L;

    public MidpointRounding Rounding => MidpointRounding.ToEven;

    public RuleDecision EvaluateTransfer(TransferCommand transfer, IBalanceReader balances)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        ArgumentNullException.ThrowIfNull(balances);

        if (!transfer.Amount.IsPositive)
        {
            return new Reject(RejectionCode.InvalidAmount);
        }

        if (transfer.From == transfer.To)
        {
            return new Reject(RejectionCode.SameAccount);
        }

        if (transfer.From != AccountId.World
            && balances.BalanceOf(transfer.From, transfer.Amount.Currency) < transfer.Amount)
        {
            return new Reject(RejectionCode.InsufficientFunds);
        }

        return new Approve(
        [
            new Posting(transfer.From, -transfer.Amount),
            new Posting(transfer.To, transfer.Amount),
        ]);
    }
}
