using Ledger.Api.Hosting;
using Ledger.Api.Security;
using Ledger.Application.Engine;
using Ledger.Application.Ports;
using Ledger.Domain.Rules;
using Ledger.Infrastructure.InputLog;
using Ledger.Infrastructure.Outcomes;
using Ledger.Infrastructure.Snapshots;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Ledger.Api.Configuration;

public static class ServiceCollectionExtensions
{
    /// <summary>Wires the engine to real storage, starts it with the app, and adds API key authentication.</summary>
    public static IServiceCollection AddLedger(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<LedgerSettings>(configuration.GetSection(LedgerSettings.Section));

        services.AddSingleton(sp => new CurrencyRegistry(Settings(sp).Currencies));
        services.AddSingleton(sp => new FileInputLog(DataPath(sp, "log")));
        services.AddSingleton<IInputLog>(sp => sp.GetRequiredService<FileInputLog>());
        services.AddSingleton<ISnapshotStore>(sp => new FileSnapshotStore(DataPath(sp, "snapshots")));
        services.AddSingleton(sp => new SqliteOutcomeStore(DataPath(sp, "outcomes.db")));
        services.AddSingleton<IOutcomeStore>(sp => sp.GetRequiredService<SqliteOutcomeStore>());
        services.AddSingleton<IClock, Ledger.Infrastructure.Time.SystemClock>();
        services.AddSingleton(_ => RuleSetRegistry.Default());
        services.AddSingleton(sp => new LedgerEngine(
            sp.GetRequiredService<IInputLog>(),
            sp.GetRequiredService<ISnapshotStore>(),
            sp.GetRequiredService<IOutcomeStore>(),
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<RuleSetRegistry>(),
            new EngineOptions
            {
                ReplyTimeout = TimeSpan.FromMilliseconds(Settings(sp).ReplyTimeoutMs),
                SnapshotInterval = Settings(sp).SnapshotInterval,
            }));
        services.AddHostedService<LedgerEngineHost>();

        services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null);
        services.AddAuthorization();
        services.AddProblemDetails();

        return services;
    }

    private static LedgerSettings Settings(IServiceProvider services) =>
        services.GetRequiredService<IOptions<LedgerSettings>>().Value;

    private static string DataPath(IServiceProvider services, string name)
    {
        var directory = Settings(services).DataDirectory;
        var root = Path.IsPathRooted(directory)
            ? directory
            : Path.Combine(services.GetRequiredService<IHostEnvironment>().ContentRootPath, directory);
        return Path.Combine(root, name);
    }
}
