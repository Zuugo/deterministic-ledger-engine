namespace Ledger.Domain.Execution;

/// <summary>The deterministic result of executing one log entry.</summary>
public abstract record Outcome(long Position);

/// <summary>The transfer was applied; its postings belong in ledger history.</summary>
public sealed record Succeeded(long Position, IReadOnlyList<Posting> Postings) : Outcome(Position);

/// <summary>The input stays in the log, but changes no balances.</summary>
public sealed record Rejected(long Position, RejectionCode Code) : Outcome(Position);

/// <summary>A repeat of an earlier transaction; carries the original outcome and changes nothing.</summary>
public sealed record Duplicate(long Position, Outcome Original) : Outcome(Position);

/// <summary>The active rule set changed at this position.</summary>
public sealed record RulesUpgraded(long Position, int FromVersion, int ToVersion) : Outcome(Position);
