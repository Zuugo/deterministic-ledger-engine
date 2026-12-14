using System.Diagnostics.CodeAnalysis;

namespace Ledger.Domain.Rules;

/// <summary>
/// Every rule set this build can execute. Old versions stay registered until
/// no replica could ever need to replay positions that used them.
/// </summary>
public sealed class RuleSetRegistry
{
    /// <summary>The version the ledger starts with at position 1.</summary>
    public const int GenesisVersion = 1;

    private readonly Dictionary<int, IRuleSet> _ruleSets;

    public RuleSetRegistry(IEnumerable<IRuleSet> ruleSets)
    {
        ArgumentNullException.ThrowIfNull(ruleSets);

        _ruleSets = [];
        foreach (var ruleSet in ruleSets)
        {
            if (!_ruleSets.TryAdd(ruleSet.Version, ruleSet))
            {
                throw new ArgumentException($"Rule set version {ruleSet.Version} is registered twice.", nameof(ruleSets));
            }
        }

        if (!_ruleSets.ContainsKey(GenesisVersion))
        {
            throw new ArgumentException($"Rule set version {GenesisVersion} is required.", nameof(ruleSets));
        }
    }

    /// <summary>The rule sets shipped in this build.</summary>
    public static RuleSetRegistry Default() => new([new RuleSetV1()]);

    public bool TryGet(int version, [MaybeNullWhen(false)] out IRuleSet ruleSet) =>
        _ruleSets.TryGetValue(version, out ruleSet);
}
