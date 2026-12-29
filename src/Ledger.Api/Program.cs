using Ledger.Api.Configuration;
using Ledger.Api.Endpoints;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddLedger(builder.Configuration);

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

app.MapTransferEndpoints();
app.MapAccountEndpoints();

app.Run();

/// <summary>Exposed so tests can host the app.</summary>
public partial class Program;
