using Ledger.Application.Ports;
using Ledger.Domain.Log;

namespace Ledger.Application.Tests.Fakes;

internal sealed class InMemoryInputLog : IInputLog
{
    private readonly Lock _lock = new();
    private readonly List<LogEntry> _entries = [];
    private readonly List<long> _terms = [];
    private readonly List<long> _readFromCalls = [];

    /// <summary>When set, each append waits for a release, like a slow disk.</summary>
    public SemaphoreSlim? AppendGate { get; set; }

    /// <summary>Time each append takes, like a real fsync.</summary>
    public TimeSpan AppendDelay { get; set; }

    /// <summary>When true, the next append throws, like a failed fsync.</summary>
    public bool FailNextAppend { get; set; }

    public IReadOnlyList<LogEntry> Entries
    {
        get
        {
            lock (_lock)
            {
                return [.. _entries];
            }
        }
    }

    public IReadOnlyList<long> ReadFromCalls
    {
        get
        {
            lock (_lock)
            {
                return [.. _readFromCalls];
            }
        }
    }

    public long LastPosition
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    public void Append(long term, IReadOnlyList<LogEntry> block)
    {
        AppendGate?.Wait();
        if (AppendDelay > TimeSpan.Zero)
        {
            Thread.Sleep(AppendDelay);
        }

        if (FailNextAppend)
        {
            FailNextAppend = false;
            throw new IOException("Simulated fsync failure.");
        }

        lock (_lock)
        {
            _entries.AddRange(block);
            _terms.AddRange(Enumerable.Repeat(term, block.Count));
        }
    }

    public void TruncateFrom(long fromPosition)
    {
        lock (_lock)
        {
            var start = (int)(fromPosition - 1);
            _entries.RemoveRange(start, _entries.Count - start);
            _terms.RemoveRange(start, _terms.Count - start);
        }
    }

    public long TermAt(long position)
    {
        lock (_lock)
        {
            return position == 0 ? 0 : _terms[(int)(position - 1)];
        }
    }

    public IEnumerable<LogEntry> ReadFrom(long fromPosition)
    {
        lock (_lock)
        {
            _readFromCalls.Add(fromPosition);
            return [.. _entries.Where(e => e.Position >= fromPosition)];
        }
    }

    public string? ChainHashAt(long position)
    {
        lock (_lock)
        {
            return position >= 1 && position <= _entries.Count ? $"hash-{position}" : null;
        }
    }
}
