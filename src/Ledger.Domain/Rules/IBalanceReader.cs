using Ledger.Domain.Values;

namespace Ledger.Domain.Rules;

/// <summary>Read-only view of balances that rule sets evaluate against.</summary>
public interface IBalanceReader
{
    Money BalanceOf(AccountId account, Currency currency);
}
