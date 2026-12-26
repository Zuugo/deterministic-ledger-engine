using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Ledger.Api.Tests;

/// <summary>Hosts the real API on real storage in a fresh temp folder, with three test clients.</summary>
public sealed class LedgerApiFactory : WebApplicationFactory<Program>
{
    public const string AdminKey = "admin-key";
    public const string ShopKey = "shop-key";
    public const string OtherKey = "other-key";

    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "ledger-api-tests-" + Guid.NewGuid().ToString("N"));

    public Action<IServiceCollectionHolder>? ConfigureServicesForTest { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ledger:DataDirectory"] = _dataDirectory,
            ["Ledger:Clients:0:Name"] = "admin",
            ["Ledger:Clients:0:KeySha256"] = Hash(AdminKey),
            ["Ledger:Clients:0:Admin"] = "true",
            ["Ledger:Clients:1:Name"] = "shop",
            ["Ledger:Clients:1:KeySha256"] = Hash(ShopKey),
            ["Ledger:Clients:1:Accounts:0"] = "shop:*",
            ["Ledger:Clients:2:Name"] = "other",
            ["Ledger:Clients:2:KeySha256"] = Hash(OtherKey),
            ["Ledger:Clients:2:Accounts:0"] = "other:*",
        }));

        if (ConfigureServicesForTest is { } configure)
        {
            builder.ConfigureServices(services => configure(new IServiceCollectionHolder(services)));
        }
    }

    public HttpClient ClientWithKey(string key)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", key);
        return client;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}

/// <summary>Lets a test swap services without the tests project referencing hosting internals.</summary>
public sealed record IServiceCollectionHolder(Microsoft.Extensions.DependencyInjection.IServiceCollection Services);
