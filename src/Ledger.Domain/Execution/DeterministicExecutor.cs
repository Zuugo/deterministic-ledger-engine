using Ledger.Domain.Log;
using Ledger.Domain.Rules;
using Ledger.Domain.Values;

namespace Ledger.Domain.Execution;

/// <summary>
/// Applies input log entries one at a time, in position order. The same log
/// under the same rule sets always produces the same outcomes and state, so
/// recovery is replay and replicas never need to vote on results.
/// </summary>
public sealed class DeterministicExecutor
{
    private readonly RuleSetRegistry _ruleSets;

    public DeterministicExecutor(RuleSetRegistry ruleSets)
        : this(ruleSets, LedgerState.Genesis())
    {
    }

    public DeterministicExecutor(RuleSetRegistry ruleSets, LedgerState state)
    {
        ArgumentNullException.ThrowIfNull(ruleSets);
        ArgumentNullException.ThrowIfNull(state);

        if (!ruleSets.TryGet(state.RuleVersion, out _))
        {
            throw new ExecutionHaltedException($"This build has no rule set version {state.RuleVersion}.");
        }

        _ruleSets = ruleSets;
        State = state;
    }

    public LedgerState State { get; }

    public Outcome Apply(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var expected = State.LastPosition + 1;
        if (entry.Position != expected)
        {
            throw new ExecutionHaltedException($"Expected log position {expected} but received {entry.Position}.");
        }

        if (entry.TimestampMs < State.LastTimestampMs)
        {
            throw new ExecutionHaltedException(
                $"Log timestamp went backwards at position {entry.Position}: {entry.TimestampMs} < {State.LastTimestampMs}.");
        }

        _ruleSets.TryGet(State.RuleVersion, out var rules);

        // Pruning only depends on the entry's timestamp, so repeating it after a halt is harmless.
        State.IdWindow.Prune(entry.TimestampMs);

        var outcome = entry.Command switch
        {
            TransferCommand transfer => ExecuteTransfer(entry, transfer, rules!),
            UpgradeRulesCommand upgrade => ExecuteUpgrade(entry, upgrade),
            _ => throw new ExecutionHaltedException($"Unsupported command {entry.Command.GetType().Name} at position {entry.Position}."),
        };

        State.Advance(entry.Position, entry.TimestampMs);
        return outcome;
    }

    private Outcome ExecuteTransfer(LogEntry entry, TransferCommand transfer, IRuleSet rules)
    {
        if (transfer.CreatedAtMs < entry.TimestampMs - rules.IdWindowMs)
        {
            return new Rejected(entry.Position, RejectionCode.Expired);
        }

        if (transfer.CreatedAtMs > entry.TimestampMs + rules.MaxClockSkewMs)
        {
            return new Rejected(entry.Position, RejectionCode.CreatedInFuture);
        }

        if (State.IdWindow.TryGet(transfer.TransactionId, out var remembered))
        {
            return remembered.Command == transfer
                ? new Duplicate(entry.Position, remembered.Outcome)
                : new Rejected(entry.Position, RejectionCode.Conflict);
        }

        Outcome outcome = rules.EvaluateTransfer(transfer, State) switch
        {
            Approve approve => ApplyPostings(entry.Position, approve.Postings),
            Reject reject => new Rejected(entry.Position, reject.Code),
            _ => throw new ExecutionHaltedException($"Rule set {rules.Version} returned an unknown decision."),
        };

        // The ID is now bound to this outcome, including a rejection.
        State.IdWindow.Remember(transfer, outcome, transfer.CreatedAtMs + rules.IdWindowMs);
        return outcome;
    }

    private Outcome ExecuteUpgrade(LogEntry entry, UpgradeRulesCommand upgrade)
    {
        if (upgrade.Version <= State.RuleVersion)
        {
            return new Rejected(entry.Position, RejectionCode.RuleVersionNotNewer);
        }

        // Rejecting here would differ from replicas that do have the version, so stop instead.
        if (!_ruleSets.TryGet(upgrade.Version, out _))
        {
            throw new ExecutionHaltedException(
                $"Position {entry.Position} upgrades to rule set {upgrade.Version}, which this build does not have.");
        }

        var from = State.RuleVersion;
        State.SetRuleVersion(upgrade.Version);
        return new RulesUpgraded(entry.Position, from, upgrade.Version);
    }

    private Outcome ApplyPostings(long position, IReadOnlyList<Posting> postings)
    {
        EnsureBalanced(position, postings);

        // Work out every new balance before changing any, so a transfer applies fully or not at all.
        var updated = new Dictionary<(AccountId Account, Currency Currency), long>();
        try
        {
            foreach (var posting in postings)
            {
                var key = (posting.Account, posting.Delta.Currency);
                var current = updated.TryGetValue(key, out var pending)
                    ? pending
                    : State.BalanceOf(posting.Account, posting.Delta.Currency).Minor;
                updated[key] = checked(current + posting.Delta.Minor);
            }
        }
        catch (OverflowException)
        {
            return new Rejected(position, RejectionCode.AmountOutOfRange);
        }

        foreach (var ((account, currency), minor) in updated)
        {
            State.SetBalance(account, currency, minor);
        }

        return new Succeeded(position, postings);
    }

    private static void EnsureBalanced(long position, IReadOnlyList<Posting> postings)
    {
        if (postings.Count == 0)
        {
            throw new ExecutionHaltedException($"Rule set approved position {position} with no postings.");
        }

        var totals = new Dictionary<Currency, Int128>();
        foreach (var posting in postings)
        {
            totals[posting.Delta.Currency] = totals.GetValueOrDefault(posting.Delta.Currency) + posting.Delta.Minor;
        }

        if (totals.Values.Any(total => total != 0))
        {
            throw new ExecutionHaltedException($"Rule set produced unbalanced postings at position {position}.");
        }
    }
}
