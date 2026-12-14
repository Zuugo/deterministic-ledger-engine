using Ledger.Domain.Values;

namespace Ledger.Domain.Execution;

/// <summary>One balance change. The postings of a transaction always sum to zero per currency.</summary>
public sealed record Posting(AccountId Account, Money Delta);
