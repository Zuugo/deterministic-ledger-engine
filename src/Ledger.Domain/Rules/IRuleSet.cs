using Ledger.Domain.Log;

namespace Ledger.Domain.Rules;

/// <summary>
/// One version of the business rules. Anything that changes outcomes belongs
/// here, including the ID window, clock skew and rounding, so that replaying an
/// old position always uses the values that applied at that position.
/// Implementations must be pure: no clock, randomness, I/O or unordered iteration.
/// </summary>
public interface IRuleSet
{
    int Version { get; }

    /// <summary>How long transaction IDs are remembered, in log milliseconds.</summary>
    long IdWindowMs { get; }

    /// <summary>How far in the future a request's creation time may be, in milliseconds.</summary>
    long MaxClockSkewMs { get; }

    /// <summary>Rounding used when calculated amounts are converted back to minor units.</summary>
    MidpointRounding Rounding { get; }

    RuleDecision EvaluateTransfer(TransferCommand transfer, IBalanceReader balances);
}
