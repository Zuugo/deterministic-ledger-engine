using Ledger.Domain.Log;
using Ledger.Domain.Values;

namespace Ledger.Domain.Tests.Execution;

/// <summary>Plays the sequencer in tests: assigns positions and a controllable log clock.</summary>
internal sealed class TestLog
{
    public static readonly Currency Usd = new("USD", 2);

    private long _position;

    public long NowMs { get; private set; } = 1_765_000_000_000;

    public List<LogEntry> Entries { get; } = [];

    public void AdvanceMs(long milliseconds) => NowMs += milliseconds;

    public LogEntry Append(Command command)
    {
        var entry = new LogEntry(++_position, NowMs, command);
        Entries.Add(entry);
        return entry;
    }

    public LogEntry Transfer(string id, AccountId from, AccountId to, long minor, long? createdAtMs = null) =>
        Append(new TransferCommand(new TransactionId(id), from, to, new Money(minor, Usd), createdAtMs ?? NowMs));
}
