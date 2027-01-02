using Ledger.Domain.Log;
using Ledger.Domain.Values;
using Ledger.Infrastructure.InputLog;

namespace Ledger.Infrastructure.Tests;

/// <summary>Cutting the tail of the log, as Raft does on a follower whose uncommitted entries differ from the leader's.</summary>
public class FileInputLogCutTests : IDisposable
{
    private const long SmallSegments = 800;
    private static readonly Currency Usd = new("USD", 2);

    private readonly TempDirectory _temp = new();

    private string LogDirectory => _temp.Sub("log");

    [Fact]
    public void Cutting_inside_a_block_keeps_the_entries_before_it()
    {
        IReadOnlyList<LogEntry> original;
        string hashAt4;
        using (var log = Build(LogDirectory))
        {
            original = [.. log.ReadFrom(1)];
            hashAt4 = log.ChainHashAt(4)!;

            log.TruncateFrom(5);

            Assert.Equal(4, log.LastPosition);
            Assert.Equal(original.Take(4), log.ReadFrom(1));
            Assert.Equal(hashAt4, log.ChainHashAt(4));
            Assert.Equal(1, log.TermAt(4));
            log.Append(3, [Transfer(5, "new-5")]);
        }

        using var reopened = new FileInputLog(LogDirectory);
        Assert.Equal(5, reopened.LastPosition);
        Assert.Equal([.. original.Take(4), Transfer(5, "new-5")], reopened.ReadFrom(1));
        Assert.Equal(hashAt4, reopened.ChainHashAt(4));
        Assert.Equal(1, reopened.TermAt(4));
        Assert.Equal(3, reopened.TermAt(5));
    }

    [Fact]
    public void Cutting_at_a_block_boundary_keeps_the_whole_blocks_before_it()
    {
        using var log = Build(LogDirectory);
        var original = log.ReadFrom(1).ToList();

        log.TruncateFrom(7);

        Assert.Equal(6, log.LastPosition);
        Assert.Equal(original.Take(6), log.ReadFrom(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => log.TermAt(7));
    }

    [Fact]
    public void Cutting_deletes_the_segment_files_after_the_cut()
    {
        using (var log = Build(LogDirectory, SmallSegments))
        {
            Assert.True(SegmentFiles().Length >= 3, "the test needs several segment files");
            log.TruncateFrom(5);
        }

        Assert.Single(SegmentFiles());
        using var reopened = new FileInputLog(LogDirectory, SmallSegments);
        Assert.Equal(4, reopened.LastPosition);
        reopened.Append(2, [Transfer(5, "after-cut")]);
        Assert.Equal(5, reopened.LastPosition);
    }

    [Fact]
    public void Cutting_everything_leaves_an_empty_log_that_starts_again_at_1()
    {
        using (var log = Build(LogDirectory, SmallSegments))
        {
            log.TruncateFrom(1);

            Assert.Equal(0, log.LastPosition);
            Assert.Empty(SegmentFiles());
            Assert.Null(log.ChainHashAt(1));
            log.Append(4, [Transfer(1, "fresh")]);
        }

        using var reopened = new FileInputLog(LogDirectory, SmallSegments);
        Assert.Equal([Transfer(1, "fresh")], reopened.ReadFrom(1));
        Assert.Equal(4, reopened.TermAt(1));
    }

    [Fact]
    public void Cutting_at_the_end_changes_nothing_and_cuts_outside_the_log_are_refused()
    {
        using var log = Build(LogDirectory);
        var last = log.LastPosition;

        log.TruncateFrom(last + 1);

        Assert.Equal(last, log.LastPosition);
        Assert.Throws<ArgumentOutOfRangeException>(() => log.TruncateFrom(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => log.TruncateFrom(last + 2));
    }

    /// <summary>
    /// Acts out a crash after every durable step of a cut: after each deleted segment,
    /// after the new copy is written, and after it is renamed into place. Whatever is on
    /// disk must open, must be a prefix of the old log, and must hold every entry
    /// before the cut.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(14)]
    public void A_crash_at_any_step_of_a_cut_keeps_every_entry_before_it(long cutAt)
    {
        for (var crashAfterStep = 0; ; crashAfterStep++)
        {
            using var temp = new TempDirectory();
            IReadOnlyList<LogEntry> original;
            string hashBeforeCut;
            var crashed = false;
            using (var log = Build(temp.Path, SmallSegments))
            {
                original = [.. log.ReadFrom(1)];
                hashBeforeCut = log.ChainHashAt(cutAt - 1)!;
                var steps = 0;
                log.AfterCutStep = _ =>
                {
                    if (steps++ == crashAfterStep)
                    {
                        throw new SimulatedCrash();
                    }
                };

                try
                {
                    log.TruncateFrom(cutAt);
                }
                catch (SimulatedCrash)
                {
                    crashed = true;
                }
            }

            using var reopened = new FileInputLog(temp.Path, SmallSegments);
            Assert.True(reopened.LastPosition >= cutAt - 1, $"crash after step {crashAfterStep} lost entries before the cut");
            Assert.Equal(original.Take((int)reopened.LastPosition), reopened.ReadFrom(1));
            Assert.Equal(hashBeforeCut, reopened.ChainHashAt(cutAt - 1));
            Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp"));

            if (!crashed)
            {
                Assert.Equal(cutAt - 1, reopened.LastPosition);
                Assert.True(crashAfterStep >= 1, "a cut should take at least one step");
                return;
            }
        }
    }

    public void Dispose() => _temp.Dispose();

    /// <summary>Fifteen entries in five blocks of three: terms 1, 1, 2, 2, 2.</summary>
    private static FileInputLog Build(string directory, long maxSegmentBytes = FileInputLog.DefaultMaxSegmentBytes)
    {
        var log = new FileInputLog(directory, maxSegmentBytes);
        for (var block = 0; block < 5; block++)
        {
            var first = (block * 3) + 1;
            log.Append(block < 2 ? 1 : 2, [Transfer(first, $"t{first}"), Transfer(first + 1, $"t{first + 1}"), Transfer(first + 2, $"t{first + 2}")]);
        }

        return log;
    }

    private string[] SegmentFiles() => Directory.GetFiles(LogDirectory, "*.seg");

    private static LogEntry Transfer(long position, string id) =>
        new(position, 1_000 + position, new TransferCommand(
            new TransactionId(id), AccountId.World, new AccountId("alice"), new Money(100 + position, Usd), 1_000));

    private sealed class SimulatedCrash : Exception;
}
