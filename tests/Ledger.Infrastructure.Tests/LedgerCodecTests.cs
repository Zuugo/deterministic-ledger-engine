using Ledger.Domain.Execution;
using Ledger.Domain.Log;
using Ledger.Domain.Values;
using Ledger.Infrastructure.Durability;
using Ledger.Infrastructure.Encoding;

namespace Ledger.Infrastructure.Tests;

public class LedgerCodecTests
{
    private static readonly Currency Usd = new("USD", 2);

    [Fact]
    public void Log_entries_round_trip()
    {
        var transfer = new LogEntry(7, 1_765_000_000_000, new TransferCommand(
            new TransactionId("t-ñ-1"), new AccountId("alice"), new AccountId("bob"), new Money(5_000, Usd), 1_764_999_999_000));
        var upgrade = new LogEntry(8, 1_765_000_000_001, new UpgradeRulesCommand(2));

        Assert.Equal(transfer, LedgerCodec.DecodeEntry(LedgerCodec.Encode(transfer)));
        Assert.Equal(upgrade, LedgerCodec.DecodeEntry(LedgerCodec.Encode(upgrade)));
    }

    [Fact]
    public void The_same_entry_always_encodes_to_the_same_bytes()
    {
        LogEntry Make() => new(1, 1, new TransferCommand(
            new TransactionId("t1"), new AccountId("alice"), new AccountId("bob"), new Money(5_000, new Currency("USD", 2)), 1));

        Assert.Equal(LedgerCodec.Encode(Make()), LedgerCodec.Encode(Make()));
    }

    [Fact]
    public void Outcomes_round_trip()
    {
        var succeeded = new Succeeded(3, [new Posting(new AccountId("alice"), new Money(-100, Usd)), new Posting(new AccountId("bob"), new Money(100, Usd))]);
        var rejected = new Rejected(4, RejectionCode.InsufficientFunds);

        var decodedSuccess = Assert.IsType<Succeeded>(RoundTrip(succeeded));
        Assert.Equal(succeeded.Position, decodedSuccess.Position);
        Assert.Equal(succeeded.Postings, decodedSuccess.Postings);
        Assert.Equal(rejected, RoundTrip(rejected));
    }

    [Fact]
    public void Unknown_kinds_are_rejected()
    {
        var bytes = LedgerCodec.Encode(new LogEntry(1, 1, new UpgradeRulesCommand(1)));
        bytes[16] = 99;

        Assert.Throws<InvalidDataException>(() => LedgerCodec.DecodeEntry(bytes));
    }

    [Fact]
    public void Durable_sync_works_on_this_platform()
    {
        using var temp = new TempDirectory();
        var path = temp.Sub("synced.bin");

        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        {
            stream.Write([1, 2, 3]);
            DurableSync.Flush(stream);
        }

        DurableSync.FlushDirectory(temp.Path);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
    }

    private static Outcome RoundTrip(Outcome outcome) =>
        LedgerCodec.Decode(LedgerCodec.Encode(w => LedgerCodec.WriteOutcome(w, outcome)), LedgerCodec.ReadOutcome);
}
