using Ledger.Application.Ports;

namespace Ledger.Application.Tests.Fakes;

internal sealed class FakeClock : IClock
{
    private long _nowMs = 1_765_000_000_000;

    public long NowMs
    {
        get => Interlocked.Read(ref _nowMs);
        set => Interlocked.Exchange(ref _nowMs, value);
    }

    public long UtcNowMs() => NowMs;
}
