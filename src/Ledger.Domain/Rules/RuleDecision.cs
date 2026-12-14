using Ledger.Domain.Execution;

namespace Ledger.Domain.Rules;

/// <summary>What a rule set decides about a transfer.</summary>
public abstract record RuleDecision;

/// <summary>Apply these postings. They must sum to zero per currency.</summary>
public sealed record Approve(IReadOnlyList<Posting> Postings) : RuleDecision;

/// <summary>Reject the transfer with this code.</summary>
public sealed record Reject(RejectionCode Code) : RuleDecision;
