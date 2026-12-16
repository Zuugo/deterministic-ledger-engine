using Ledger.Domain.Execution;
using Ledger.Domain.Values;

namespace Ledger.Application.Snapshots;

/// <summary>
/// Ledger state right after <see cref="Position"/>. Lists are in canonical
/// order, so two replicas at the same position produce identical snapshots.
/// </summary>
public sealed record LedgerSnapshot(
    long Position,
    long TimestampMs,
    int RuleVersion,
    string LogHash,
    IReadOnlyList<SnapshotBalance> Balances,
    IReadOnlyList<IdWindow.Entry> IdWindow)
{
    public LedgerState ToState() =>
        LedgerState.Restore(
            Position,
            TimestampMs,
            RuleVersion,
            Balances.Select(b => (b.Account, b.Balance)),
            IdWindow);
}

public sealed record SnapshotBalance(AccountId Account, Money Balance);
