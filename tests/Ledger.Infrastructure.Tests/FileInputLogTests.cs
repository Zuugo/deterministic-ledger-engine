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
            log.Append(1, [Transfer(1, "mint-1", 10_000), Transfer(2, "mint-2", 500)]);
            log.Append(1, [new LogEntry(3, 2_000, new UpgradeRulesCommand(2))]);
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
        log.Append(1, [Transfer(1, "a", 1), Transfer(2, "b", 2), Transfer(3, "c", 3)]);
        log.Append(1, [Transfer(4, "d", 4)]);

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

        first.Append(1, [Transfer(1, "t1", 5_000), Transfer(2, "t2", 700)]);
        second.Append(1, [Transfer(1, "t1", 5_000), Transfer(2, "t2", 700)]);
        changed.Append(1, [Transfer(1, "t1", 5_001), Transfer(2, "t2", 700)]);

        Assert.Equal(first.ChainHashAt(2), second.ChainHashAt(2));
        Assert.NotEqual(first.ChainHashAt(2), changed.ChainHashAt(2));
    }

    [Fact]
    public void A_torn_last_block_is_cut_off_and_the_log_carries_on()
    {
        long intactLength;
        using (var log = new FileInputLog(LogDirectory))
        {
            log.Append(1, [Transfer(1, "t1", 1)]);
            log.Append(1, [Transfer(2, "t2", 2)]);
            intactLength = new FileInfo(SingleSegment()).Length;
            log.Append(1, [Transfer(3, "t3", 3), Transfer(4, "t4", 4)]);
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
            reopened.Append(1, [Transfer(3, "t3-retry", 3)]);
        }

        using var again = new FileInputLog(LogDirectory);
        Assert.Equal(["t1", "t2", "t3-retry"], again.ReadFrom(1).Select(e => ((TransferCommand)e.Command).TransactionId.Value));
    }

    [Fact]
    public void A_half_written_header_at_the_end_is_cut_off()
    {
        using (var log = new FileInputLog(LogDirectory))
        {
            log.Append(1, [Transfer(1, "t1", 1)]);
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
            log.Append(1, [Transfer(1, "t1", 1)]);
            log.Append(1, [Transfer(2, "t2", 2)]);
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
                log.Append(1, [Transfer(i, $"t{i}", i)]);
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
                log.Append(1, [Transfer(i, $"t{i}", i)]);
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
        log.Append(1, [Transfer(1, "t1", 1)]);

        Assert.Throws<ArgumentException>(() => log.Append(1, [Transfer(3, "t3", 3)]));
        log.Append(1, [Transfer(2, "t2", 2)]);
        Assert.Equal(2, log.LastPosition);
    }

    public void Dispose() => _temp.Dispose();

    private string SingleSegment() => Assert.Single(Directory.GetFiles(LogDirectory, "*.seg"));

    [Fact]
    public void Each_block_keeps_its_term_across_reopening()
    {
        using (var log = new FileInputLog(LogDirectory))
        {
            log.Append(1, [Transfer(1, "a", 1), Transfer(2, "b", 2)]);
            log.Append(3, [Transfer(3, "c", 3)]);
        }

        using var reopened = new FileInputLog(LogDirectory);

        Assert.Equal(0, reopened.TermAt(0));
        Assert.Equal(1, reopened.TermAt(1));
        Assert.Equal(1, reopened.TermAt(2));
        Assert.Equal(3, reopened.TermAt(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => reopened.TermAt(4));
    }

    [Fact]
    public void Terms_never_go_down_along_the_log()
    {
        using var log = new FileInputLog(LogDirectory);
        log.Append(3, [Transfer(1, "a", 1)]);

        Assert.Throws<ArgumentException>(() => log.Append(2, [Transfer(2, "b", 2)]));
        Assert.Equal(1, log.LastPosition);
        log.Append(3, [Transfer(2, "b", 2)]);
        Assert.Equal(2, log.LastPosition);
    }

    /// <summary>
    /// A segment written by the build before terms existed (block format 1): three
    /// entries in two blocks. It must still open, with the same entries and chain hash,
    /// and read as term 0.
    /// </summary>
    private const string SegmentWrittenBeforeTerms =
        "TEJMSwEBAgAAAMcAAAA/AAAAAQAAAAAAAADoAwAAAAAAAAEGbWludC0xBkB3b3JsZApzaG9wOmFsaWNlA1VTRAIQJwAAAAAAAIQD"
        + "AAAAAAAAlCT90CEV6v4XNG159+5Yvne7IOxDhoxpL+HX3Qk7YHZAAAAAAgAAAAAAAADoAwAAAAAAAAEFcGF5LTEKc2hvcDphbGlj"
        + "ZQhzaG9wOmJvYgNVU0QCxAkAAAAAAAC2AwAAAAAAAE6w5HVt++amVp6w32eCxXgL+CSGkJtIv2MAY+tfABaFoYniS1Laccbx2sZG"
        + "N15DXrZTVz97goEAkRll/0+ujxdMQkxLAQEBAAAAOQAAABUAAAADAAAAAAAAANAHAAAAAAAAAgIAAAAsTI2i7Wm6BAqHA2mpIHME"
        + "XnyZ4nsMX0bNIZY6VOwKuVHQi8HvlOEv7dbDelBRT2LCO1mCH0JWvSBEu3SfgiXL";

    private const string ChainHashBeforeTerms = "2c4c8da2ed69ba040a870369a92073045e7c99e27b0c5f46cd21963a54ec0ab9";

    [Fact]
    public void A_log_written_before_terms_still_opens_as_term_0()
    {
        Directory.CreateDirectory(LogDirectory);
        File.WriteAllBytes(Path.Combine(LogDirectory, "00000000000000000001.seg"), Convert.FromBase64String(SegmentWrittenBeforeTerms));

        using (var log = new FileInputLog(LogDirectory))
        {
            Assert.Equal(3, log.LastPosition);
            Assert.Equal(ChainHashBeforeTerms, log.ChainHashAt(3));
            Assert.Equal([0L, 0L, 0L], new[] { log.TermAt(1), log.TermAt(2), log.TermAt(3) });
            Assert.Equal(
                [
                    new LogEntry(1, 1_000, new TransferCommand(new TransactionId("mint-1"), AccountId.World, new AccountId("shop:alice"), new Money(10_000, Usd), 900)),
                    new LogEntry(2, 1_000, new TransferCommand(new TransactionId("pay-1"), new AccountId("shop:alice"), new AccountId("shop:bob"), new Money(2_500, Usd), 950)),
                    new LogEntry(3, 2_000, new UpgradeRulesCommand(2)),
                ],
                log.ReadFrom(1));

            // New blocks go after the old ones in the same file.
            log.Append(1, [new LogEntry(4, 3_000, new UpgradeRulesCommand(3))]);
        }

        using var reopened = new FileInputLog(LogDirectory);
        Assert.Equal(4, reopened.LastPosition);
        Assert.Equal(0, reopened.TermAt(3));
        Assert.Equal(1, reopened.TermAt(4));
        Assert.Equal(ChainHashBeforeTerms, reopened.ChainHashAt(3));
    }

    [Fact]
    public void A_block_in_an_unknown_newer_format_stops_the_log_from_opening()
    {
        using (var log = new FileInputLog(LogDirectory))
        {
            log.Append(1, [Transfer(1, "a", 1)]);
        }

        // Pretend a newer build wrote the last block. It must not be mistaken for a torn write and cut off.
        var segment = Directory.GetFiles(LogDirectory).Single();
        var bytes = File.ReadAllBytes(segment);
        bytes[4] = 9;
        File.WriteAllBytes(segment, bytes);

        var error = Assert.Throws<LogCorruptedException>(() => new FileInputLog(LogDirectory));
        Assert.Contains("block format 9", error.Message, StringComparison.Ordinal);
        Assert.Equal(bytes.Length, new FileInfo(segment).Length);
    }

    private static LogEntry Transfer(long position, string id, long minor) =>
        new(position, 1_000 + position, new TransferCommand(
            new TransactionId(id), AccountId.World, new AccountId("alice"), new Money(minor, Usd), 1_000));
}
