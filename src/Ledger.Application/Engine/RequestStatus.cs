using Ledger.Domain.Execution;

namespace Ledger.Application.Engine;

/// <summary>What a client is told about a request, on submit or when it checks later.</summary>
public abstract record RequestStatus
{
    private RequestStatus()
    {
    }

    /// <summary>The outcome is final.</summary>
    public sealed record Completed(Outcome Outcome) : RequestStatus;

    /// <summary>Durably in the log at <paramref name="Position"/>; the outcome is not published yet.</summary>
    public sealed record Accepted(long Position) : RequestStatus;

    /// <summary>Not durable yet. Check again by transaction ID, or retry with the same ID.</summary>
    public sealed record Pending : RequestStatus;

    /// <summary>The engine has no record of this transaction ID.</summary>
    public sealed record NotFound : RequestStatus;
}
