namespace Ledger.Application.Ports;

/// <summary>Wall-clock time. Only the sequencer reads it; execution never does.</summary>
public interface IClock
{
    long UtcNowMs();
}
