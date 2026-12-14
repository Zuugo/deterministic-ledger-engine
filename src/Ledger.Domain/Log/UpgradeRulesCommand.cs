namespace Ledger.Domain.Log;

/// <summary>
/// Switches the active rule set. Because it is sequenced like any other input,
/// every replica switches at exactly the same position.
/// </summary>
public sealed record UpgradeRulesCommand(int Version) : Command;
