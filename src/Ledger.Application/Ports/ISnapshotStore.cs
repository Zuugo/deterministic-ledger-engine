using Ledger.Application.Snapshots;

namespace Ledger.Application.Ports;

public interface ISnapshotStore
{
    /// <summary>Saves atomically: a reader sees the whole snapshot or none of it.</summary>
    void Save(LedgerSnapshot snapshot);

    /// <summary>Snapshots that pass their own integrity check, newest first.</summary>
    IEnumerable<LedgerSnapshot> ValidSnapshotsNewestFirst();
}
