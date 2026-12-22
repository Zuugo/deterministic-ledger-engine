using System.Collections.Immutable;
using Ledger.Domain.Execution;
using Ledger.Domain.Values;

namespace Ledger.Application.Reads;

/// <summary>
/// Balances as of one durable log position. A view never changes after it is
/// made: the publisher builds the next one on the side and swaps it in, so a
/// reader always sees a whole block's changes or none of them.
/// </summary>
public sealed class BalanceView
{
    private readonly ImmutableDictionary<BalanceKey, long> _balances;

    private BalanceView(long position, ImmutableDictionary<BalanceKey, long> balances)
    {
        Position = position;
        _balances = balances;
    }

    /// <summary>The last durable log position these balances include.</summary>
    public long Position { get; }

    public Money BalanceOf(AccountId account, Currency currency)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(currency);
        return new Money(_balances.GetValueOrDefault(new BalanceKey(account, currency)), currency);
    }

    /// <summary>Non-zero balances in canonical order: account, then currency code, both ordinal.</summary>
    public IReadOnlyList<(AccountId Account, Money Balance)> All() =>
        [.. _balances
            .OrderBy(b => b.Key.Account)
            .ThenBy(b => b.Key.Currency.Code, StringComparer.Ordinal)
            .Select(b => (b.Key.Account, new Money(b.Value, b.Key.Currency)))];

    /// <summary>The view of a recovered state. Only call it with state that is entirely durable.</summary>
    internal static BalanceView Of(LedgerState state) =>
        new(
            state.LastPosition,
            state.Balances().ToImmutableDictionary(b => new BalanceKey(b.Account, b.Balance.Currency), b => b.Balance.Minor));

    /// <summary>A new view with a durable block's successful postings applied. This view is left unchanged.</summary>
    internal BalanceView With(long position, IEnumerable<Outcome> outcomes)
    {
        var next = _balances.ToBuilder();
        foreach (var outcome in outcomes)
        {
            if (outcome is not Succeeded succeeded)
            {
                continue;
            }

            foreach (var posting in succeeded.Postings)
            {
                var key = new BalanceKey(posting.Account, posting.Delta.Currency);
                var minor = checked(next.GetValueOrDefault(key) + posting.Delta.Minor);
                if (minor == 0)
                {
                    next.Remove(key);
                }
                else
                {
                    next[key] = minor;
                }
            }
        }

        return new BalanceView(position, next.ToImmutable());
    }

    private readonly record struct BalanceKey(AccountId Account, Currency Currency);
}
