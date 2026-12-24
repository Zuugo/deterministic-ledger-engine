using Ledger.Application.Ports;
using Ledger.Domain.Execution;
using Ledger.Domain.Values;
using Ledger.Infrastructure.Outcomes;

namespace Ledger.Infrastructure.Tests;

public class SqliteOutcomeStoreTests : IDisposable
{
    private static readonly Currency Usd = new("USD", 2);
    private static readonly TransactionId T1 = new("t1");

    private readonly TempDirectory _temp = new();

    private string DatabasePath => _temp.Sub("outcomes.db");

    [Fact]
    public void Outcomes_and_progress_survive_reopening()
    {
        using (var store = new SqliteOutcomeStore(DatabasePath))
        {
            store.Record(5, [new OutcomeBinding(T1, Paid(position: 4))]);
        }

        using var reopened = new SqliteOutcomeStore(DatabasePath);

        Assert.Equal(5, reopened.RecordedThrough);
        Assert.True(reopened.TryGet(T1, out var outcome));
        var succeeded = Assert.IsType<Succeeded>(outcome);
        Assert.Equal(4, succeeded.Position);
        Assert.Equal(Paid(position: 4).Postings, succeeded.Postings);
        Assert.False(reopened.TryGet(new TransactionId("unknown"), out _));
    }

    [Fact]
    public void The_newest_binding_wins_and_recording_again_changes_nothing()
    {
        using var store = new SqliteOutcomeStore(DatabasePath);

        store.Record(10, [new OutcomeBinding(T1, new Rejected(10, RejectionCode.InsufficientFunds))]);
        store.Record(3, [new OutcomeBinding(T1, Paid(position: 3))]);

        Assert.True(store.TryGet(T1, out var outcome));
        Assert.Equal(new Rejected(10, RejectionCode.InsufficientFunds), outcome);
        Assert.Equal(10, store.RecordedThrough);
    }

    [Fact]
    public void A_block_with_no_bindings_still_moves_progress()
    {
        using var store = new SqliteOutcomeStore(DatabasePath);

        store.Record(7, []);

        Assert.Equal(7, store.RecordedThrough);
    }

    public void Dispose() => _temp.Dispose();

    private static Succeeded Paid(long position) =>
        new(position, [new Posting(new AccountId("alice"), new Money(-100, Usd)), new Posting(new AccountId("bob"), new Money(100, Usd))]);
}
