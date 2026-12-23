using Ledger.Application.Snapshots;
using Ledger.Domain.Execution;
using Ledger.Domain.Log;
using Ledger.Domain.Values;
using Ledger.Infrastructure.Snapshots;

namespace Ledger.Infrastructure.Tests;

public class FileSnapshotStoreTests : IDisposable
{
    private static readonly Currency Usd = new("USD", 2);
    private static readonly AccountId Alice = new("alice");
    private static readonly AccountId Bob = new("bob");

    private readonly TempDirectory _temp = new();

    [Fact]
    public void A_saved_snapshot_reads_back_the_same()
    {
        var snapshot = Sample(position: 10);
        new FileSnapshotStore(_temp.Path).Save(snapshot);

        var loaded = Assert.Single(new FileSnapshotStore(_temp.Path).ValidSnapshotsNewestFirst());

        Assert.Equal(Describe(snapshot), Describe(loaded));
    }

    [Fact]
    public void Snapshots_come_newest_first_and_damaged_ones_are_skipped()
    {
        var store = new FileSnapshotStore(_temp.Path);
        store.Save(Sample(position: 2));
        store.Save(Sample(position: 4));
        store.Save(Sample(position: 6));

        var newest = _temp.Sub("00000000000000000006.snap");
        var bytes = File.ReadAllBytes(newest);
        bytes[^40] ^= 0xFF;
        File.WriteAllBytes(newest, bytes);

        Assert.Equal([4L, 2L], store.ValidSnapshotsNewestFirst().Select(s => s.Position));
    }

    [Fact]
    public void A_leftover_temp_file_from_a_crash_is_ignored()
    {
        var store = new FileSnapshotStore(_temp.Path);
        store.Save(Sample(position: 2));
        File.WriteAllBytes(_temp.Sub("00000000000000000004.snap.tmp"), [1, 2, 3]);

        Assert.Equal([2L], store.ValidSnapshotsNewestFirst().Select(s => s.Position));
    }

    [Fact]
    public void The_same_state_always_writes_the_same_bytes()
    {
        var reordered = Sample(position: 3) with
        {
            Balances = [.. Sample(position: 3).Balances.Reverse()],
        };

        Assert.Equal(FileSnapshotStore.Encode(Sample(position: 3)), FileSnapshotStore.Encode(reordered));
    }

    public void Dispose() => _temp.Dispose();

    private static LedgerSnapshot Sample(long position)
    {
        var paid = new TransferCommand(new TransactionId("t1"), Alice, Bob, new Money(3_000, Usd), 1_000);
        var broke = new TransferCommand(new TransactionId("t2"), Bob, Alice, new Money(9_000, Usd), 1_001);
        return new LedgerSnapshot(
            position,
            1_765_000_000_000,
            1,
            "abc123",
            [new SnapshotBalance(AccountId.World, new Money(-10_000, Usd)), new SnapshotBalance(Alice, new Money(7_000, Usd)), new SnapshotBalance(Bob, new Money(3_000, Usd))],
            [
                new IdWindow.Entry(paid, new Succeeded(2, [new Posting(Alice, new Money(-3_000, Usd)), new Posting(Bob, new Money(3_000, Usd))]), 90_000_000),
                new IdWindow.Entry(broke, new Rejected(3, RejectionCode.InsufficientFunds), 90_000_001),
            ]);
    }

    private static string Describe(LedgerSnapshot s) =>
        string.Join("|",
            s.Position, s.TimestampMs, s.RuleVersion, s.LogHash,
            string.Join(",", s.Balances.Select(b => $"{b.Account}={b.Balance}")),
            string.Join(",", s.IdWindow.Select(e => $"{e.Command}/{Describe(e.Outcome)}/{e.ExpiresAtMs}")));

    private static string Describe(Outcome outcome) => outcome switch
    {
        Succeeded ok => $"{ok.Position}:" + string.Join(";", ok.Postings),
        _ => outcome.ToString(),
    };
}
