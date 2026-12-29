using System.Security.Claims;
using Ledger.Api.Configuration;
using Ledger.Domain.Values;

namespace Ledger.Api.Security;

/// <summary>Who is calling, and which accounts they may spend from and view.</summary>
public sealed class Caller
{
    private const string AdminClaim = "ledger:admin";
    private const string AccountClaim = "ledger:account";

    private readonly IReadOnlyList<string> _accounts;

    private Caller(string name, bool isAdmin, IReadOnlyList<string> accounts)
    {
        Name = name;
        IsAdmin = isAdmin;
        _accounts = accounts;
    }

    public string Name { get; }

    public bool IsAdmin { get; }

    public static Caller From(ClaimsPrincipal user) =>
        new(
            user.Identity?.Name ?? "",
            user.HasClaim(AdminClaim, "true"),
            [.. user.FindAll(AccountClaim).Select(c => c.Value)]);

    internal static IEnumerable<Claim> ClaimsFor(ApiClientSettings client) =>
    [
        new Claim(ClaimTypes.Name, client.Name),
        new Claim(AdminClaim, client.Admin ? "true" : "false"),
        .. client.Accounts.Select(account => new Claim(AccountClaim, account)),
    ];

    /// <summary>Only an admin may move money out of @world; otherwise the account must match one of the caller's patterns.</summary>
    public bool MayUse(AccountId account)
    {
        if (IsAdmin)
        {
            return true;
        }

        if (account == AccountId.World)
        {
            return false;
        }

        return _accounts.Any(pattern => pattern.EndsWith('*')
            ? account.Value.StartsWith(pattern[..^1], StringComparison.Ordinal)
            : string.Equals(account.Value, pattern, StringComparison.Ordinal));
    }
}
