namespace Ledger.Domain.Execution;

public static class OutcomeExtensions
{
    /// <summary>
    /// True when a transfer's outcome is the one its transaction ID is now bound
    /// to: a success or a business rejection. Expired, future-dated and
    /// conflicting requests, and duplicates, leave the ID's binding unchanged.
    /// </summary>
    public static bool BindsTransactionId(this Outcome outcome) => outcome switch
    {
        Succeeded => true,
        Rejected rejected => rejected.Code is not (
            RejectionCode.Expired
            or RejectionCode.CreatedInFuture
            or RejectionCode.Conflict
            or RejectionCode.RuleVersionNotNewer),
        _ => false,
    };
}
