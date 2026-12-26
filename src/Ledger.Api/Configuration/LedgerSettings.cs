namespace Ledger.Api.Configuration;

/// <summary>The "Ledger" section of configuration.</summary>
public sealed class LedgerSettings
{
    public const string Section = "Ledger";

    /// <summary>Folder for the input log, snapshots and outcome store. Relative paths start at the app's content root.</summary>
    public string DataDirectory { get; set; } = "data";

    /// <summary>
    /// Supported currency codes and their decimal places. Never change a currency's
    /// decimal places once it has been used: every stored amount records them.
    /// </summary>
    public Dictionary<string, int> Currencies { get; set; } = [];

    /// <summary>Who may call the API. With no clients configured, every request is refused.</summary>
    public List<ApiClientSettings> Clients { get; set; } = [];

    public int ReplyTimeoutMs { get; set; } = 2_000;

    public long SnapshotInterval { get; set; } = 100_000;
}

public sealed class ApiClientSettings
{
    public string Name { get; set; } = "";

    /// <summary>SHA-256 of the client's API key, as lowercase hex. The key itself is never stored.</summary>
    public string KeySha256 { get; set; } = "";

    /// <summary>An admin may spend from any account, including @world.</summary>
    public bool Admin { get; set; }

    /// <summary>Accounts this client may spend from and view: exact names, or a prefix ending in '*' such as "shop:*".</summary>
    public List<string> Accounts { get; set; } = [];
}
