namespace Ledger.Infrastructure.InputLog;

/// <summary>
/// The log is damaged somewhere other than its very end, so the damage did not
/// come from an unfinished write. The engine must not start; a person has to investigate.
/// </summary>
public sealed class LogCorruptedException : Exception
{
    public LogCorruptedException(string message)
        : base(message)
    {
    }

    public LogCorruptedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
