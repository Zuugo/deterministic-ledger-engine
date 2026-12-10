using Ledger.Domain.Rules;
using Ledger.Domain.Values;

namespace Ledger.Domain.Execution;

/// <summary>
/// Everything execution depends on: balances, the last applied position and
/// timestamp, the active rule version and the ID window. Only the executor
/// changes it.
/// </summary>
public sealed class LedgerState : IBalanceReader
{
    // Zero balances are removed, so identical histories always hold identical keys.
    private readonly Dictionary<BalanceKey, long> _balances = [];

    private LedgerState(int ruleVersion)
    {
        RuleVersion = ruleVersion;
    }

    /// <summary>Position of the last applied log entry; 0 before the first.</summary>
    public long LastPosition { get; private set; }

    public long LastTimestampMs { get; private set; }

    public int RuleVersion { get; private set; }

    public IdWindow IdWindow { get; } = new();

    public static LedgerState Genesis() => new(RuleSetRegistry.GenesisVersion);

    public Money BalanceOf(AccountId account, Currency currency)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(currency);
        return new Money(_balances.GetValueOrDefault(new BalanceKey(account, currency)), currency);
    }

    /// <summary>Non-zero balances in canonical order: account, then currency code, both ordinal.</summary>
    public IReadOnlyList<(AccountId Account, Money Balance)> Balances() =>
        [.. _balances
            .OrderBy(b => b.Key.Account)
            .ThenBy(b => b.Key.Currency.Code, StringComparer.Ordinal)
            .Select(b => (b.Key.Account, new Money(b.Value, b.Key.Currency)))];

    internal void SetBalance(AccountId account, Currency currency, long minor)
    {
        var key = new BalanceKey(account, currency);
        if (minor == 0)
        {
            _balances.Remove(key);
        }
        else
        {
            _balances[key] = minor;
        }
    }

    internal void SetRuleVersion(int version) => RuleVersion = version;

    internal void Advance(long position, long timestampMs)
    {
        LastPosition = position;
        LastTimestampMs = timestampMs;
    }

    private readonly record struct BalanceKey(AccountId Account, Currency Currency);
}
