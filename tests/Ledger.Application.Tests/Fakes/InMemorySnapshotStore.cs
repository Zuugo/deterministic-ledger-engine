using Ledger.Application.Ports;
using Ledger.Application.Snapshots;

namespace Ledger.Application.Tests.Fakes;

internal sealed class InMemorySnapshotStore : ISnapshotStore
{
    private readonly Lock _lock = new();
    private readonly List<LedgerSnapshot> _saved = [];

    public IReadOnlyList<LedgerSnapshot> Saved
    {
        get
        {
            lock (_lock)
            {
                return [.. _saved];
            }
        }
    }

    public void Save(LedgerSnapshot snapshot)
    {
        lock (_lock)
        {
            _saved.Add(snapshot);
        }
    }

    public IEnumerable<LedgerSnapshot> ValidSnapshotsNewestFirst()
    {
        lock (_lock)
        {
            return [.. _saved.OrderByDescending(s => s.Position)];
        }
    }
}
