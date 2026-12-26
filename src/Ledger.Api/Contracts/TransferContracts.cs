namespace Ledger.Api.Contracts;

/// <summary>
/// A transfer as clients send it. Amounts are whole minor units (cents for USD);
/// <see cref="CreatedAtMs"/> is when the client first created the request, and
/// retries must send the same value.
/// </summary>
public sealed record TransferRequest(
    string? TransactionId,
    string? From,
    string? To,
    long? AmountMinor,
    string? Currency,
    long? CreatedAtMs);

/// <summary>
/// Status is "succeeded", "rejected", "accepted" (durable, outcome not ready) or
/// "pending" (not durable yet). Replayed is true when this answers a retry.
/// </summary>
public sealed record TransferResponse(
    string TransactionId,
    string Status,
    long? Position = null,
    string? Code = null,
    bool Replayed = false,
    IReadOnlyList<PostingResponse>? Postings = null);

public sealed record PostingResponse(string Account, long AmountMinor, string Currency);

public sealed record BalancesResponse(string Account, long AsOfPosition, IReadOnlyList<BalanceResponse> Balances);

public sealed record BalanceResponse(string Currency, long AmountMinor);
