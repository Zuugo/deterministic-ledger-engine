using System.Net;
using System.Net.Http.Json;
using System.Text;
using Ledger.Api.Contracts;
using Ledger.Application.Ports;
using Ledger.Domain.Log;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Api.Tests;

public sealed class TransferApiTests : IDisposable
{
    private readonly LedgerApiFactory _factory = new();
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    [Fact]
    public async Task Health_reports_the_engine_is_running()
    {
        var response = await _factory.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Requests_without_a_valid_key_are_refused()
    {
        var noKey = await _factory.CreateClient().PostAsJsonAsync("/transfers", Transfer("t1", "@world", "shop:1", 100));
        var wrongKey = await _factory.ClientWithKey("guess").PostAsJsonAsync("/transfers", Transfer("t1", "@world", "shop:1", 100));

        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongKey.StatusCode);
    }

    [Fact]
    public async Task An_admin_brings_money_in_and_the_owner_sees_the_balance()
    {
        var mint = await _factory.ClientWithKey(LedgerApiFactory.AdminKey)
            .PostAsJsonAsync("/transfers", Transfer("mint-1", "@world", "shop:1", 5_000));
        var body = await mint.Content.ReadFromJsonAsync<TransferResponse>();

        Assert.Equal(HttpStatusCode.OK, mint.StatusCode);
        Assert.Equal("succeeded", body!.Status);
        Assert.Contains(body.Postings!, p => p is { Account: "shop:1", AmountMinor: 5_000, Currency: "USD" });

        var balances = await _factory.ClientWithKey(LedgerApiFactory.ShopKey)
            .GetFromJsonAsync<BalancesResponse>("/accounts/shop:1/balances");

        Assert.True(balances!.AsOfPosition >= body.Position);
        Assert.Equal([new BalanceResponse("USD", 5_000)], balances.Balances);
    }

    [Fact]
    public async Task Only_an_admin_can_take_money_from_world()
    {
        var response = await _factory.ClientWithKey(LedgerApiFactory.ShopKey)
            .PostAsJsonAsync("/transfers", Transfer("free-money", "@world", "shop:1", 1_000_000));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_client_cannot_spend_or_view_someone_elses_account()
    {
        await Mint("other:1", 5_000);
        var shop = _factory.ClientWithKey(LedgerApiFactory.ShopKey);

        var spend = await shop.PostAsJsonAsync("/transfers", Transfer("steal", "other:1", "shop:1", 5_000));
        var view = await shop.GetAsync("/accounts/other:1/balances");

        Assert.Equal(HttpStatusCode.Forbidden, spend.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, view.StatusCode);
    }

    [Fact]
    public async Task Insufficient_funds_is_422_and_a_retry_gets_the_same_answer()
    {
        var shop = _factory.ClientWithKey(LedgerApiFactory.ShopKey);
        var transfer = Transfer("t1", "shop:1", "shop:2", 1_000);

        var first = await shop.PostAsJsonAsync("/transfers", transfer);
        var retry = await shop.PostAsJsonAsync("/transfers", transfer);
        var retryBody = await retry.Content.ReadFromJsonAsync<TransferResponse>();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, first.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, retry.StatusCode);
        Assert.Equal("InsufficientFunds", retryBody!.Code);
        Assert.True(retryBody.Replayed);
    }

    [Fact]
    public async Task Reusing_an_id_for_a_different_transfer_is_409()
    {
        await Mint("shop:1", 5_000);
        var shop = _factory.ClientWithKey(LedgerApiFactory.ShopKey);

        await shop.PostAsJsonAsync("/transfers", Transfer("t1", "shop:1", "shop:2", 1_000));
        var reused = await shop.PostAsJsonAsync("/transfers", Transfer("t1", "shop:1", "shop:2", 4_000));

        Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
    }

    [Theory]
    [InlineData("""{"transactionId":"t1","from":"shop:1","to":"shop:2","amountMinor":0,"currency":"USD","createdAtMs":1}""")]
    [InlineData("""{"transactionId":"t1","from":"shop:1","to":"shop:2","amountMinor":50.5,"currency":"USD","createdAtMs":1}""")]
    [InlineData("""{"transactionId":"t1","from":"shop:1","to":"shop:2","amountMinor":100,"currency":"XYZ","createdAtMs":1}""")]
    [InlineData("""{"transactionId":"t1","from":"shop:1","to":"shop:2","amountMinor":9007199254740992,"currency":"USD","createdAtMs":1}""")]
    [InlineData("""{"transactionId":"t1","from":"shop:1","to":"shop:1","amountMinor":100,"currency":"USD","createdAtMs":1}""")]
    [InlineData("""{"from":"shop:1","to":"shop:2","amountMinor":100,"currency":"USD","createdAtMs":1}""")]
    [InlineData("""{"transactionId":"t1","from":"shop:1","to":"shop:2","amountMinor":100,"currency":"USD"}""")]
    public async Task Malformed_requests_are_400_and_never_reach_the_log(string json)
    {
        var response = await _factory.ClientWithKey(LedgerApiFactory.AdminKey)
            .PostAsync("/transfers", new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var health = await _factory.CreateClient().GetFromJsonAsync<HealthBody>("/health");
        Assert.Equal(0, health!.Position);
    }

    [Fact]
    public async Task A_transfer_can_be_looked_up_later()
    {
        await Mint("shop:1", 5_000);
        var shop = _factory.ClientWithKey(LedgerApiFactory.ShopKey);

        var found = await shop.GetFromJsonAsync<TransferResponse>("/transfers/mint-shop:1");
        var missing = await shop.GetAsync("/transfers/never-sent");

        Assert.Equal("succeeded", found!.Status);
        Assert.NotNull(found.Postings);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task A_stopped_engine_answers_503()
    {
        using var factory = new LedgerApiFactory
        {
            ConfigureServicesForTest = holder => holder.Services.AddSingleton<IInputLog, FailingInputLog>(),
        };
        var admin = factory.ClientWithKey(LedgerApiFactory.AdminKey);

        var first = await admin.PostAsJsonAsync("/transfers", Transfer("t1", "@world", "shop:1", 100));
        var second = await admin.PostAsJsonAsync("/transfers", Transfer("t2", "@world", "shop:1", 100));
        var health = await factory.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
    }

    public void Dispose() => _factory.Dispose();

    private async Task Mint(string account, long amountMinor)
    {
        var response = await _factory.ClientWithKey(LedgerApiFactory.AdminKey)
            .PostAsJsonAsync("/transfers", Transfer($"mint-{account}", "@world", account, amountMinor));
        response.EnsureSuccessStatusCode();
    }

    private TransferRequest Transfer(string id, string from, string to, long amountMinor) =>
        new(id, from, to, amountMinor, "USD", _now);

    private sealed record HealthBody(string Status, long Position);

    private sealed class FailingInputLog : IInputLog
    {
        public long LastPosition => 0;

        public void Append(long term, IReadOnlyList<LogEntry> block) => throw new IOException("Simulated disk failure.");

        public void TruncateFrom(long fromPosition) => throw new IOException("Simulated disk failure.");

        public long TermAt(long position) => 0;

        public IEnumerable<LogEntry> ReadFrom(long fromPosition) => [];

        public string? ChainHashAt(long position) => null;
    }
}
