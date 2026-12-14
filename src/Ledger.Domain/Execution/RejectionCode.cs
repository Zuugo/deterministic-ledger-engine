namespace Ledger.Domain.Execution;

/// <summary>Why an input was rejected. Every replica reaches the same code for the same input.</summary>
public enum RejectionCode
{
    /// <summary>The amount is zero or negative.</summary>
    InvalidAmount,

    /// <summary>The sender and receiver are the same account.</summary>
    SameAccount,

    /// <summary>The sender's balance does not cover the amount.</summary>
    InsufficientFunds,

    /// <summary>The resulting balance would not fit in a 64-bit amount.</summary>
    AmountOutOfRange,

    /// <summary>The request was created before the ID window and may be a forgotten duplicate.</summary>
    Expired,

    /// <summary>The request claims a creation time beyond the allowed clock skew.</summary>
    CreatedInFuture,

    /// <summary>The transaction ID is already in use with different contents.</summary>
    Conflict,

    /// <summary>A rule upgrade named a version that is not newer than the active one.</summary>
    RuleVersionNotNewer,
}
