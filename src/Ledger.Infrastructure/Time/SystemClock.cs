using Ledger.Application.Ports;

namespace Ledger.Infrastructure.Time;

/// <summary>The machine's clock in Unix milliseconds. Only the sequencer reads it.</summary>
public sealed class SystemClock : IClock
{
    public long UtcNowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
