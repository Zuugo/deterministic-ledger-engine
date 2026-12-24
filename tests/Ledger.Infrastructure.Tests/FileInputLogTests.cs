using Ledger.Domain.Log;
using Ledger.Domain.Values;
using Ledger.Infrastructure.InputLog;

namespace Ledger.Infrastructure.Tests;

public class FileInputLogTests : IDisposable
{
    private static readonly Currency Usd = new("USD", 2);

    private readonly TempDirectory _temp = new();

    private string LogDirectory => _temp.Sub("log");

    [Fact]
    public void Entries_survive_reopening_with_the_same_hashes()
    {
        string hashAt2, hashAt3;
        using (var log = new FileInputLog(LogDirectory))
        {
            log.Append([Transfer(1, "mint-1", 10_000), Transfer(2, "mint-2", 500)]);
            log.Append([new LogEntry(3, 2_000, new UpgradeRulesCommand(2))]);
            hashAt2 = log.ChainHashAt(2)!;
            hashAt3 = log.ChainHashAt(3)!;
        }

        using var reopened = new FileInputLog(LogDirectory);

        Assert.Equal(3, reopened.LastPosition);
        Assert.Equal([Transfer(1, "mint-1", 10_000), Transfer(2, "mint-2", 500), new LogEntry(3, 2_000, new UpgradeRulesCommand(2))], reopened.ReadFrom(1));
        Assert.Equal(hashAt2, reopened.ChainHashAt(2));
        Assert.Equal(hashAt3, reopened.ChainHashAt(3));
        Assert.Null(reopened.ChainHashAt(4));
    }

    [Fact]
    public void Reading_can_start_in_the_middle_of_a_block()
    {
        using var log = new FileInputLog(LogDirectory);
        log.Append([Transfer(1, "a", 1), Transfer(2, "b", 2), Transfer(3, "c", 3)]);
        log.Append([Transfer(4, "d", 4)]);

        Assert.Equal([2L, 3L, 4L], log.ReadFrom(2).Select(e => e.Position));
        Assert.Empty(log.ReadFrom(5));
    }

    [Fact]
    public void The_same_history_gives_the_same_hashes_and_any_change_alters_them()
    {
        using var other = new TempDirectory();
        using var first = new FileInputLog(LogDirectory);
        using var second = new FileInputLog(other.Path);
        using var changedDirectory = new TempDirectory();
        using var changed = new FileInputLog(changedDirectory.Path);

        first.Append([Transfer(1, "t1", 5_000), Transfer(2, "t2", 700)]);
        second.Append([Transfer(1, "t1", 5_000), Transfer(2, "t2", 700)]);
        changed.Append([Transfer(1, "t1", 5_001), Transfer(2, "t2", 700)]);

        Assert.Equal(first.ChainHashAt(2), second.ChainHashAt(2));
        Assert.NotEqual(first.ChainHashAt(2), changed.ChainHashAt(2));
    }

    [Fact]
    public void A_torn_last_block_is_cut_off_and_the_log_carries_on()
    {
        long intactLength;
        using (var log = new FileInputLog(LogDirectory))
        {
            log.Append([Transfer(1, "t1", 1)]);
            log.Append([Transfer(2, "t2", 2)]);
            intactLength = new FileInfo(SingleSegment()).Length;
            log.Append([Transfer(3, "t3", 3), Transfer(4, "t4", 4)]);
        }

        // The power went out partway through the third block.
        using (var stream = new FileStream(SingleSegment(), FileMode.Open))
        {
            stream.SetLength(intactLength + 20);
        }

        using (var reopened = new FileInputLog(LogDirectory))
        {
            Assert.Equal(2, reopened.LastPosition);
            Assert.Equal(intactLength, new FileInfo(SingleSegment()).Length);
            reopened.Append([Transfer(3, "t3-retry", 3)]);
        }

        using var again = new FileInputLog(LogDirectory);
        Assert.Equal(["t1", "t2", "t3-retry"], again.ReadFrom(1).Select(e => ((TransferCommand)e.Command).TransactionId.Value));
    }

    [Fact]
    public void A_half_written_header_at_the_end_is_cut_off()
    {
        using (var log = new FileInputLog(LogDirectory))
        {
            log.Append([Transfer(1, "t1", 1)]);
        }

        var intactLength = new FileInfo(SingleSegment()).Length;
        using (var stream = new FileStream(SingleSegment(), FileMode.Append))
        {
            stream.Write("LBL"u8);
        }

        using var reopened = new FileInputLog(LogDirectory);

        Assert.Equal(1, reopened.LastPosition);
        Assert.Equal(intactLength, new FileInfo(SingleSegment()).Length);
    }

    [Fact]
    public void Damage_before_the_end_stops_the_log_and_leaves_the_file_alone()
    {
        using (var log = new FileInputLog(LogDirectory))
        {
            log.Append([Transfer(1, "t1", 1)]);
            log.Append([Transfer(2, "t2", 2)]);
        }

        var bytes = File.ReadAllBytes(SingleSegment());
        bytes[30] ^= 0xFF;
        File.WriteAllBytes(SingleSegment(), bytes);

        Assert.Throws<LogCorruptedException>(() => new FileInputLog(LogDirectory));
        Assert.Equal(bytes, File.ReadAllBytes(SingleSegment()));
    }

    [Fact]
    public void Blocks_roll_over_into_new_segments()
    {
        using (var log = new FileInputLog(LogDirectory, maxSegmentBytes: 300))
        {
            for (var i = 1; i <= 6; i++)
            {
                log.Append([Transfer(i, $"t{i}", i)]);
            }
        }

        Assert.True(Directory.GetFiles(LogDirectory, "*.seg").Length > 1);

        using var reopened = new FileInputLog(LogDirectory, maxSegmentBytes: 300);
        Assert.Equal(Enumerable.Range(1, 6).Select(i => (long)i), reopened.ReadFrom(1).Select(e => e.Position));
        Assert.Equal([4L, 5L, 6L], reopened.ReadFrom(4).Select(e => e.Position));
    }

    [Fact]
    public void Damage_at_the_end_of_an_older_segment_still_stops_the_log()
    {
        using (var log = new FileInputLog(LogDirectory, maxSegmentBytes: 300))
        {
            for (var i = 1; i <= 6; i++)
            {
                log.Append([Transfer(i, $"t{i}", i)]);
            }
        }

        var oldest = Directory.GetFiles(LogDirectory, "*.seg").Order(StringComparer.Ordinal).First();
        using (var stream = new FileStream(oldest, FileMode.Open))
        {
            stream.SetLength(stream.Length - 5);
        }

        Assert.Throws<LogCorruptedException>(() => new FileInputLog(LogDirectory, maxSegmentBytes: 300));
    }

    [Fact]
    public void Appends_must_continue_the_positions()
    {
        using var log = new FileInputLog(LogDirectory);
        log.Append([Transfer(1, "t1", 1)]);

        Assert.Throws<ArgumentException>(() => log.Append([Transfer(3, "t3", 3)]));
        log.Append([Transfer(2, "t2", 2)]);
        Assert.Equal(2, log.LastPosition);
    }

    public void Dispose() => _temp.Dispose();

    private string SingleSegment() => Assert.Single(Directory.GetFiles(LogDirectory, "*.seg"));

    private static LogEntry Transfer(long position, string id, long minor) =>
        new(position, 1_000 + position, new TransferCommand(
            new TransactionId(id), AccountId.World, new AccountId("alice"), new Money(minor, Usd), 1_000));
}
