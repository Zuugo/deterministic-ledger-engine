using Ledger.Application.Engine;

namespace Ledger.Api.Hosting;

/// <summary>
/// Recovers and starts the engine before the app serves requests, and stops it
/// cleanly on shutdown. If the log is damaged, startup fails instead of serving
/// a ledger that might be wrong.
/// </summary>
public sealed class LedgerEngineHost(LedgerEngine engine) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        engine.Start();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken) => await engine.DisposeAsync();
}
