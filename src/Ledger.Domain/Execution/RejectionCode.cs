namespace Ledger.Domain.Execution;

/// <summary>
/// Why an input was rejected. Every replica reaches the same code for the same input.
/// The numbers are stored on disk: never renumber a code or reuse a retired number.
/// </summary>
public enum RejectionCode
{
    /// <summary>The amount is zero or negative.</summary>
    InvalidAmount = 1,

    /// <summary>The sender and receiver are the same account.</summary>
    SameAccount = 2,

    /// <summary>The sender's balance does not cover the amount.</summary>
    InsufficientFunds = 3,

    /// <summary>The resulting balance would not fit in a 64-bit amount.</summary>
    AmountOutOfRange = 4,

    /// <summary>The request was created before the ID window and may be a forgotten duplicate.</summary>
    Expired = 5,

    /// <summary>The request claims a creation time beyond the allowed clock skew.</summary>
    CreatedInFuture = 6,

    /// <summary>The transaction ID is already in use with different contents.</summary>
    Conflict = 7,

    /// <summary>A rule upgrade named a version that is not newer than the active one.</summary>
    RuleVersionNotNewer = 8,
}
