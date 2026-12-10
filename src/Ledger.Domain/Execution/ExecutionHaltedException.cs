namespace Ledger.Domain.Execution;

/// <summary>
/// Thrown when a replica must stop instead of producing an outcome, because
/// any outcome it produced could differ from other replicas' (a gap in the log,
/// a timestamp going backwards, or a rule version this build does not have).
/// The replica resumes from the same position once the cause is fixed.
/// </summary>
public sealed class ExecutionHaltedException : Exception
{
    public ExecutionHaltedException(string message)
        : base(message)
    {
    }
}
