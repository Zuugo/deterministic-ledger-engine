namespace Ledger.Application.Engine;

/// <summary>
/// The engine has stopped because its memory may no longer match the log (a
/// failed write or an execution halt). Restart it to recover from the log.
/// </summary>
public sealed class EngineFaultedException : Exception
{
    public EngineFaultedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
