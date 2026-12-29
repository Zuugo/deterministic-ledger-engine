using System.Security.Claims;
using Ledger.Api.Configuration;
using Ledger.Api.Contracts;
using Ledger.Api.Security;
using Ledger.Application.Engine;
using Ledger.Domain.Execution;
using Ledger.Domain.Values;

namespace Ledger.Api.Endpoints;

/// <summary>
/// POST /transfers answers with a status that tells the client what to do next:
/// 200 done; 202 check back or retry with the same ID; 409 the ID was reused for
/// a different transfer; 422 refused, and retrying the same ID gets the same answer;
/// 503 the ledger is down, retry later with the same ID.
/// </summary>
public static class TransferEndpoints
{
    public static void MapTransferEndpoints(this IEndpointRouteBuilder app)
    {
        var transfers = app.MapGroup("/transfers").RequireAuthorization();
        transfers.MapPost("", SubmitAsync);
        transfers.MapGet("/{transactionId}", Get);
    }

    private static async Task<IResult> SubmitAsync(
        TransferRequest request,
        ClaimsPrincipal user,
        LedgerEngine engine,
        CurrencyRegistry currencies,
        CancellationToken cancellationToken)
    {
        if (!TransferRequestValidator.TryCreate(request, currencies, out var command, out var errors))
        {
            return Results.ValidationProblem(errors);
        }

        if (!Caller.From(user).MayUse(command!.From))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Not allowed",
                detail: $"This API key may not spend from '{command.From}'.");
        }

        RequestStatus status;
        try
        {
            status = await engine.SubmitAsync(command, cancellationToken);
        }
        catch (Exception exception) when (exception is EngineFaultedException or InvalidOperationException)
        {
            return Unavailable();
        }

        var id = command.TransactionId.Value;
        return status switch
        {
            RequestStatus.Completed completed => FromOutcome(id, completed.Outcome, replayed: false),
            RequestStatus.Accepted accepted => Results.Accepted(Location(id), new TransferResponse(id, "accepted", accepted.Position)),
            _ => Results.Accepted(Location(id), new TransferResponse(id, "pending")),
        };
    }

    private static IResult Get(string transactionId, ClaimsPrincipal user, LedgerEngine engine)
    {
        TransactionId id;
        try
        {
            id = new TransactionId(transactionId);
        }
        catch (ArgumentException)
        {
            return Results.NotFound();
        }

        var caller = Caller.From(user);
        return engine.GetStatus(id) switch
        {
            RequestStatus.Completed completed => Results.Ok(Describe(id.Value, Unwrap(completed.Outcome), caller)),
            RequestStatus.Accepted accepted => Results.Ok(new TransferResponse(id.Value, "accepted", accepted.Position)),
            RequestStatus.Pending => Results.Ok(new TransferResponse(id.Value, "pending")),
            _ => Results.NotFound(),
        };
    }

    private static IResult FromOutcome(string id, Outcome outcome, bool replayed) => outcome switch
    {
        Duplicate duplicate => FromOutcome(id, duplicate.Original, replayed: true),
        Succeeded succeeded => Results.Ok(new TransferResponse(id, "succeeded", succeeded.Position, Replayed: replayed, Postings: Postings(succeeded))),
        Rejected { Code: RejectionCode.Conflict } conflict => Results.Conflict(new TransferResponse(id, "rejected", conflict.Position, nameof(RejectionCode.Conflict))),
        Rejected rejected => Results.UnprocessableEntity(new TransferResponse(id, "rejected", rejected.Position, rejected.Code.ToString(), replayed)),
        _ => Unavailable(),
    };

    /// <summary>Postings name accounts, so they are only shown to a caller allowed on one of them.</summary>
    private static TransferResponse Describe(string id, Outcome outcome, Caller caller) => outcome switch
    {
        Succeeded succeeded => new TransferResponse(
            id,
            "succeeded",
            succeeded.Position,
            Postings: succeeded.Postings.Any(p => caller.MayUse(p.Account)) ? Postings(succeeded) : null),
        Rejected rejected => new TransferResponse(id, "rejected", rejected.Position, rejected.Code.ToString()),
        _ => new TransferResponse(id, "pending"),
    };

    private static Outcome Unwrap(Outcome outcome) => outcome is Duplicate duplicate ? duplicate.Original : outcome;

    private static List<PostingResponse> Postings(Succeeded succeeded) =>
        [.. succeeded.Postings.Select(p => new PostingResponse(p.Account.Value, p.Delta.Minor, p.Delta.Currency.Code))];

    private static string Location(string id) => $"/transfers/{Uri.EscapeDataString(id)}";

    private static IResult Unavailable() =>
        Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Ledger unavailable",
            detail: "The ledger is not accepting requests right now. Retry later with the same transaction ID.");
}
