using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Ledger.Application.Ports;
using Ledger.Domain.Log;
using Ledger.Infrastructure.Durability;
using Ledger.Infrastructure.Encoding;

namespace Ledger.Infrastructure.InputLog;

/// <summary>
/// The input log on disk: a folder of segment files named by their first position,
/// each holding sealed blocks. A block is written and synced as one unit:
/// <code>
/// "LBLK" | format version (1 byte) | hash algorithm (1 byte) | term (int64) | entry count (int32) | payload length (int32)
/// payload: for each entry { entry length (int32) | entry bytes | chain hash (32 bytes) }
/// checksum: SHA-256 of everything above (32 bytes)
/// </code>
/// Every entry in a block belongs to the block's term, and terms never go down along
/// the log. Blocks in format 1, written before replication, have no term field and
/// are read as term 0.
/// <para>
/// An entry's chain hash is SHA-256(previous entry's chain hash | entry bytes), starting
/// from 32 zero bytes. The term is covered by the block checksum, not the chain. On
/// open, a torn block at the very end of the log (an unfinished write) is cut off;
/// damage anywhere else, or a block in a format this build does not know, throws
/// <see cref="LogCorruptedException"/>.
/// </para>
/// <para>
/// <see cref="TruncateFrom"/> cuts the tail so that a power cut at any moment leaves a
/// prefix of the old log that still holds every entry before the cut: later segments
/// are deleted first, newest first; then the segment holding the cut is rewritten as a
/// new copy (whole blocks before the cut, plus a new block for the entries of the cut
/// block that stay), synced, and renamed over the old file in one step.
/// </para>
/// </summary>
public sealed class FileInputLog : IInputLog, IDisposable
{
    public const long DefaultMaxSegmentBytes = 64L * 1024 * 1024;

    private const byte FormatVersion = 2;
    private const byte FormatBeforeTerms = 1;
    private const byte Sha256Algorithm = 1;
    private const int HeaderSize = 22;
    private const int HeaderSizeBeforeTerms = 14;
    private const int FixedStartSize = 6;
    private const int HashSize = 32;
    private const string SegmentExtension = ".seg";
    private const string TempExtension = ".tmp";

    private static readonly byte[] Magic = "LBLK"u8.ToArray();

    private readonly Lock _lock = new();
    private readonly string _directory;
    private readonly long _maxSegmentBytes;
    private readonly List<Segment> _segments = [];
    private readonly List<BlockLocation> _blocks = [];
    private FileStream? _current;
    private long _currentLength;
    private byte[] _lastHash = new byte[HashSize];
    private long _lastTerm;
    private bool _failed;

    public FileInputLog(string directory, long maxSegmentBytes = DefaultMaxSegmentBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegmentBytes, 1);

        _directory = Path.GetFullPath(directory);
        _maxSegmentBytes = maxSegmentBytes;
        Directory.CreateDirectory(_directory);
        Load();
    }

    /// <summary>Position of the last durable entry; 0 for an empty log.</summary>
    public long LastPosition { get; private set; }

    /// <summary>
    /// For tests only: called after each durable step of a cut, so a test can throw
    /// there to act out a crash at exactly that moment.
    /// </summary>
    internal Action<string>? AfterCutStep { get; set; }

    public void Append(long term, IReadOnlyList<LogEntry> block)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(term);
        ArgumentNullException.ThrowIfNull(block);
        if (block.Count == 0)
        {
            throw new ArgumentException("A block needs at least one entry.", nameof(block));
        }

        lock (_lock)
        {
            if (_failed)
            {
                throw new InvalidOperationException("An earlier append failed. Reopen the log to recover from what is on disk.");
            }

            if (term < _lastTerm)
            {
                throw new ArgumentException(
                    $"Term {term} is older than the log's last term {_lastTerm}; terms never go down along the log.",
                    nameof(term));
            }

            for (var i = 0; i < block.Count; i++)
            {
                var expected = LastPosition + 1 + i;
                if (block[i].Position != expected)
                {
                    throw new ArgumentException($"Expected position {expected} but got {block[i].Position}.", nameof(block));
                }
            }

            var (bytes, lastHash) = EncodeBlock(term, block, _lastHash);
            long offset;
            try
            {
                if (_current is null || (_currentLength > 0 && _currentLength + bytes.Length > _maxSegmentBytes))
                {
                    StartSegment(block[0].Position);
                }

                offset = _currentLength;
                _current!.Write(bytes);
                DurableSync.Flush(_current);
            }
            catch
            {
                // What reached the disk is unknown; only reopening can tell.
                _failed = true;
                throw;
            }

            _blocks.Add(new BlockLocation(_segments.Count - 1, offset, block[0].Position, block.Count, term, lastHash));
            _currentLength += bytes.Length;
            LastPosition += block.Count;
            _lastHash = lastHash;
            _lastTerm = term;
        }
    }

    public IEnumerable<LogEntry> ReadFrom(long fromPosition)
    {
        List<BlockLocation> blocks;
        List<Segment> segments;
        byte[] previousHash;
        lock (_lock)
        {
            if (fromPosition > LastPosition || _blocks.Count == 0)
            {
                return [];
            }

            var start = fromPosition <= 1 ? 0 : FindBlock(fromPosition);
            blocks = _blocks.GetRange(start, _blocks.Count - start);
            segments = [.. _segments];
            previousHash = start == 0 ? new byte[HashSize] : _blocks[start - 1].LastHash;
        }

        return Read(blocks, segments, previousHash, fromPosition);
    }

    /// <summary>
    /// Removes every entry from <paramref name="fromPosition"/> on. Cutting at
    /// <see cref="LastPosition"/> + 1 changes nothing. Readers must not be reading while
    /// a cut runs. If it throws, reopen the log to see what is on disk: always a prefix
    /// of the log before the cut, holding every entry before <paramref name="fromPosition"/>.
    /// </summary>
    public void TruncateFrom(long fromPosition)
    {
        lock (_lock)
        {
            if (_failed)
            {
                throw new InvalidOperationException("An earlier write failed. Reopen the log to recover from what is on disk.");
            }

            if (fromPosition < 1 || fromPosition > LastPosition + 1)
            {
                throw new ArgumentOutOfRangeException(nameof(fromPosition), fromPosition, $"A cut must fall between 1 and {LastPosition + 1}.");
            }

            if (fromPosition == LastPosition + 1)
            {
                return;
            }

            try
            {
                _current?.Dispose();
                _current = null;
                DeleteSegmentsFrom(fromPosition);
                RewriteLastSegmentUpTo(fromPosition);

                LastPosition = fromPosition - 1;
                _lastHash = _blocks.Count == 0 ? new byte[HashSize] : _blocks[^1].LastHash;
                _lastTerm = _blocks.Count == 0 ? 0 : _blocks[^1].Term;
                if (_segments.Count > 0)
                {
                    _current = new FileStream(_segments[^1].Path, FileMode.Open, FileAccess.Write, FileShare.Read, bufferSize: 0);
                    _currentLength = _current.Seek(0, SeekOrigin.End);
                }
            }
            catch
            {
                // What reached the disk is unknown; only reopening can tell.
                _failed = true;
                throw;
            }
        }
    }

    public long TermAt(long position)
    {
        lock (_lock)
        {
            if (position == 0)
            {
                return 0;
            }

            if (position < 0 || position > LastPosition)
            {
                throw new ArgumentOutOfRangeException(nameof(position), position, $"The log holds positions 1 to {LastPosition}.");
            }

            return _blocks[FindBlock(position)].Term;
        }
    }

    public string? ChainHashAt(long position)
    {
        lock (_lock)
        {
            if (position < 1 || position > LastPosition)
            {
                return null;
            }

            var index = FindBlock(position);
            var location = _blocks[index];
            if (position == location.LastPositionInBlock)
            {
                return Convert.ToHexStringLower(location.LastHash);
            }

            var previousHash = index == 0 ? new byte[HashSize] : _blocks[index - 1].LastHash;
            using var stream = OpenForReading(_segments[location.SegmentIndex].Path);
            var (_, entries) = ParseBlock(ReadBlock(stream, location.Offset), location.FirstPosition, previousHash, Describe(location));
            return Convert.ToHexStringLower(entries[(int)(position - location.FirstPosition)].ChainHash);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _current?.Dispose();
            _current = null;
        }
    }

    /// <summary>Step 1 of a cut: delete whole segments that start at or after the cut, newest first.</summary>
    private void DeleteSegmentsFrom(long fromPosition)
    {
        while (_segments.Count > 0 && _segments[^1].FirstPosition >= fromPosition)
        {
            var segment = _segments[^1];
            File.Delete(segment.Path);
            DurableSync.FlushDirectory(_directory);
            _segments.RemoveAt(_segments.Count - 1);
            _blocks.RemoveAll(block => block.SegmentIndex == _segments.Count);
            AfterCutStep?.Invoke("deleted " + Path.GetFileName(segment.Path));
        }
    }

    /// <summary>
    /// Step 2 of a cut: if the last segment still holds entries at or after the cut,
    /// write a new copy that ends just before it, sync it, and rename it over the old file.
    /// </summary>
    private void RewriteLastSegmentUpTo(long fromPosition)
    {
        if (_blocks.Count == 0 || _blocks[^1].LastPositionInBlock < fromPosition)
        {
            return;
        }

        var cutIndex = FindBlock(fromPosition);
        var cut = _blocks[cutIndex];
        var segment = _segments[cut.SegmentIndex];
        var previousHash = cutIndex == 0 ? new byte[HashSize] : _blocks[cutIndex - 1].LastHash;
        var keep = (int)(fromPosition - cut.FirstPosition);
        var tempPath = Path.ChangeExtension(segment.Path, TempExtension);
        BlockLocation? kept = null;

        using (var source = OpenForReading(segment.Path))
        using (var copy = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0))
        {
            CopyPrefix(source, copy, cut.Offset);
            if (keep > 0)
            {
                var (_, entries) = ParseBlock(ReadBlock(source, cut.Offset), cut.FirstPosition, previousHash, Describe(cut));
                var (bytes, lastHash) = EncodeBlock(cut.Term, [.. entries.Take(keep).Select(e => e.Entry)], previousHash);
                copy.Write(bytes);
                kept = cut with { Count = keep, LastHash = lastHash };
            }

            DurableSync.Flush(copy);
        }

        AfterCutStep?.Invoke("copied " + Path.GetFileName(segment.Path));
        File.Move(tempPath, segment.Path, overwrite: true);
        DurableSync.FlushDirectory(_directory);
        _blocks.RemoveRange(cutIndex, _blocks.Count - cutIndex);
        if (kept is not null)
        {
            _blocks.Add(kept);
        }

        AfterCutStep?.Invoke("renamed " + Path.GetFileName(segment.Path));
    }

    private static void CopyPrefix(FileStream source, FileStream destination, long length)
    {
        source.Seek(0, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        var remaining = length;
        while (remaining > 0)
        {
            var read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0)
            {
                throw new LogCorruptedException($"{Path.GetFileName(source.Name)} ended while it was being copied.");
            }

            destination.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    private void Load()
    {
        // A temp file is a cut that never reached its rename, so the old segment is still
        // in place and the copy can be thrown away.
        foreach (var temp in Directory.GetFiles(_directory, "*" + TempExtension).Where(f => f.EndsWith(TempExtension, StringComparison.Ordinal)))
        {
            File.Delete(temp);
        }

        var files = Directory.GetFiles(_directory, "*" + SegmentExtension)
            .Where(f => f.EndsWith(SegmentExtension, StringComparison.Ordinal))
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToList();

        var expectedPosition = 1L;
        var previousHash = new byte[HashSize];
        var previousTerm = 0L;

        for (var s = 0; s < files.Count; s++)
        {
            var path = files[s];
            var name = Path.GetFileName(path);
            var isLastSegment = s == files.Count - 1;

            if (ParseSegmentName(name) != expectedPosition)
            {
                throw new LogCorruptedException($"Segment {name} should start at position {expectedPosition}.");
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0 && !isLastSegment)
            {
                throw new LogCorruptedException($"Segment {name} is empty but is not the last segment.");
            }

            _segments.Add(new Segment(path, expectedPosition));
            var segmentIndex = _segments.Count - 1;
            var offset = 0;

            while (offset < bytes.Length)
            {
                // A block this build cannot read must stop the log from opening, never be
                // mistaken for a torn write and cut off.
                if (StartsBlockInUnknownFormat(bytes, offset, out var unknownFormat))
                {
                    throw new LogCorruptedException($"The block at byte {offset} of {name} uses block format {unknownFormat}, which this build cannot read.");
                }

                if (!IsSealedBlockAt(bytes, offset, out var blockLength))
                {
                    // A power cut can only tear the end of the log. Anything sealed after the
                    // damage means the damage came from somewhere else.
                    if (isLastSegment && !HasSealedBlockAfter(bytes, offset + 1))
                    {
                        Truncate(path, offset);
                        break;
                    }

                    throw new LogCorruptedException($"Damaged block in {name} at byte {offset}, with intact data after it.");
                }

                var location = new BlockLocation(segmentIndex, offset, expectedPosition, 0, 0, []);
                var (term, entries) = ParseBlock(bytes.AsSpan(offset, blockLength), expectedPosition, previousHash, Describe(location, name));
                if (term < previousTerm)
                {
                    throw new LogCorruptedException($"The {Describe(location, name)} has term {term}, older than the term {previousTerm} before it.");
                }

                previousHash = entries[^1].ChainHash;
                previousTerm = term;
                _blocks.Add(location with { Count = entries.Count, Term = term, LastHash = previousHash });
                expectedPosition += entries.Count;
                offset += blockLength;
            }
        }

        LastPosition = expectedPosition - 1;
        _lastHash = previousHash;
        _lastTerm = previousTerm;

        if (_segments.Count > 0)
        {
            _current = new FileStream(_segments[^1].Path, FileMode.Open, FileAccess.Write, FileShare.Read, bufferSize: 0);
            _currentLength = _current.Seek(0, SeekOrigin.End);
        }
    }

    private void StartSegment(long firstPosition)
    {
        _current?.Dispose();
        var path = Path.Combine(_directory, firstPosition.ToString("D20", CultureInfo.InvariantCulture) + SegmentExtension);
        _current = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 0);

        // The new file must still exist after a power cut, not just its contents.
        DurableSync.FlushDirectory(_directory);
        _segments.Add(new Segment(path, firstPosition));
        _currentLength = 0;
    }

    private IEnumerable<LogEntry> Read(List<BlockLocation> blocks, List<Segment> segments, byte[] previousHash, long fromPosition)
    {
        FileStream? stream = null;
        var openSegment = -1;
        try
        {
            foreach (var location in blocks)
            {
                if (location.SegmentIndex != openSegment)
                {
                    stream?.Dispose();
                    stream = OpenForReading(segments[location.SegmentIndex].Path);
                    openSegment = location.SegmentIndex;
                }

                var (_, entries) = ParseBlock(ReadBlock(stream!, location.Offset), location.FirstPosition, previousHash, Describe(location));
                previousHash = entries[^1].ChainHash;

                foreach (var parsed in entries)
                {
                    if (parsed.Entry.Position >= fromPosition)
                    {
                        yield return parsed.Entry;
                    }
                }
            }
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private int FindBlock(long position)
    {
        int low = 0, high = _blocks.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (_blocks[mid].FirstPosition <= position)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return low;
    }

    private string Describe(BlockLocation location, string? name = null) =>
        $"block at byte {location.Offset} of {name ?? Path.GetFileName(_segments[location.SegmentIndex].Path)}";

    private static (byte[] Bytes, byte[] LastHash) EncodeBlock(long term, IReadOnlyList<LogEntry> entries, byte[] previousHash)
    {
        using var payload = new MemoryStream();
        var hash = previousHash;
        Span<byte> length = stackalloc byte[4];
        foreach (var entry in entries)
        {
            var entryBytes = LedgerCodec.Encode(entry);
            hash = Chain(hash, entryBytes);
            BinaryPrimitives.WriteInt32LittleEndian(length, entryBytes.Length);
            payload.Write(length);
            payload.Write(entryBytes);
            payload.Write(hash);
        }

        var payloadBytes = payload.ToArray();
        var block = new byte[HeaderSize + payloadBytes.Length + HashSize];
        Magic.CopyTo(block, 0);
        block[4] = FormatVersion;
        block[5] = Sha256Algorithm;
        BinaryPrimitives.WriteInt64LittleEndian(block.AsSpan(6), term);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(14), entries.Count);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(18), payloadBytes.Length);
        payloadBytes.CopyTo(block, HeaderSize);
        SHA256.HashData(block.AsSpan(0, HeaderSize + payloadBytes.Length), block.AsSpan(HeaderSize + payloadBytes.Length));
        return (block, hash);
    }

    /// <summary>
    /// Reads a sealed block's term and entries and checks them: format, hash algorithm,
    /// positions and the hash chain.
    /// </summary>
    private static (long Term, List<ParsedEntry> Entries) ParseBlock(ReadOnlySpan<byte> block, long expectedFirstPosition, byte[] previousHash, string where)
    {
        var headerSize = HeaderSizeFor(block[4]);
        if (headerSize < 0)
        {
            throw new LogCorruptedException($"The {where} uses block format {block[4]}, which this build cannot read.");
        }

        if (block[5] != Sha256Algorithm)
        {
            throw new LogCorruptedException($"The {where} uses hash algorithm {block[5]}, which this build cannot check.");
        }

        var term = block[4] == FormatBeforeTerms ? 0 : BinaryPrimitives.ReadInt64LittleEndian(block[6..]);
        if (term < 0)
        {
            throw new LogCorruptedException($"The {where} has a negative term.");
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(block[(headerSize - 8)..]);
        var payload = block.Slice(headerSize, BinaryPrimitives.ReadInt32LittleEndian(block[(headerSize - 4)..]));
        var entries = new List<ParsedEntry>(count);
        var hash = previousHash;
        var offset = 0;

        for (var i = 0; i < count; i++)
        {
            if (payload.Length - offset < 4)
            {
                throw new LogCorruptedException($"The {where} ends before entry {i}.");
            }

            var entryLength = BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]);
            offset += 4;
            if (entryLength <= 0 || payload.Length - offset < entryLength + HashSize)
            {
                throw new LogCorruptedException($"The {where} has a bad length for entry {i}.");
            }

            var entryBytes = payload.Slice(offset, entryLength).ToArray();
            offset += entryLength;
            hash = Chain(hash, entryBytes);
            if (!payload.Slice(offset, HashSize).SequenceEqual(hash))
            {
                throw new LogCorruptedException($"The hash chain breaks at entry {i} of the {where}.");
            }

            offset += HashSize;

            LogEntry entry;
            try
            {
                entry = LedgerCodec.DecodeEntry(entryBytes);
            }
            catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException or ArgumentException)
            {
                throw new LogCorruptedException($"Entry {i} of the {where} cannot be read.", exception);
            }

            if (entry.Position != expectedFirstPosition + i)
            {
                throw new LogCorruptedException($"Entry {i} of the {where} has position {entry.Position}, expected {expectedFirstPosition + i}.");
            }

            entries.Add(new ParsedEntry(entry, hash));
        }

        if (count <= 0 || offset != payload.Length)
        {
            throw new LogCorruptedException($"The {where} has unexpected contents.");
        }

        return (term, entries);
    }

    /// <summary>Header length for a block format, or -1 for a format this build does not know.</summary>
    private static int HeaderSizeFor(byte format) => format switch
    {
        FormatBeforeTerms => HeaderSizeBeforeTerms,
        FormatVersion => HeaderSize,
        _ => -1,
    };

    private static bool StartsBlockInUnknownFormat(ReadOnlySpan<byte> bytes, int offset, out byte format)
    {
        format = 0;
        if (bytes.Length - offset < FixedStartSize || !bytes.Slice(offset, Magic.Length).SequenceEqual(Magic))
        {
            return false;
        }

        format = bytes[offset + 4];
        return HeaderSizeFor(format) < 0;
    }

    private static bool IsSealedBlockAt(ReadOnlySpan<byte> bytes, int offset, out int blockLength)
    {
        blockLength = 0;
        var available = bytes.Length - offset;
        if (available < FixedStartSize || !bytes.Slice(offset, Magic.Length).SequenceEqual(Magic))
        {
            return false;
        }

        var headerSize = HeaderSizeFor(bytes[offset + 4]);
        if (headerSize < 0 || available < headerSize + HashSize)
        {
            return false;
        }

        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(bytes[(offset + headerSize - 4)..]);
        if (payloadLength <= 0 || payloadLength > available - headerSize - HashSize)
        {
            return false;
        }

        Span<byte> checksum = stackalloc byte[HashSize];
        SHA256.HashData(bytes.Slice(offset, headerSize + payloadLength), checksum);
        if (!checksum.SequenceEqual(bytes.Slice(offset + headerSize + payloadLength, HashSize)))
        {
            return false;
        }

        blockLength = headerSize + payloadLength + HashSize;
        return true;
    }

    private static bool HasSealedBlockAfter(byte[] bytes, int start)
    {
        var position = start;
        while (position < bytes.Length)
        {
            var found = bytes.AsSpan(position).IndexOf(Magic);
            if (found < 0)
            {
                return false;
            }

            if (IsSealedBlockAt(bytes, position + found, out _))
            {
                return true;
            }

            position += found + 1;
        }

        return false;
    }

    private static byte[] ReadBlock(FileStream stream, long offset)
    {
        stream.Seek(offset, SeekOrigin.Begin);
        var start = new byte[FixedStartSize];
        stream.ReadExactly(start);
        var headerSize = HeaderSizeFor(start[4]);
        if (headerSize < 0)
        {
            throw new LogCorruptedException($"The block at byte {offset} of {Path.GetFileName(stream.Name)} changed format after the log was opened.");
        }

        var header = new byte[headerSize];
        start.CopyTo(header, 0);
        stream.ReadExactly(header.AsSpan(FixedStartSize));
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(headerSize - 4));
        var block = new byte[headerSize + payloadLength + HashSize];
        header.CopyTo(block, 0);
        stream.ReadExactly(block.AsSpan(headerSize));

        if (!IsSealedBlockAt(block, 0, out _))
        {
            throw new LogCorruptedException($"The block at byte {offset} of {Path.GetFileName(stream.Name)} was damaged after the log was opened.");
        }

        return block;
    }

    private static byte[] Chain(byte[] previousHash, byte[] entryBytes)
    {
        var buffer = new byte[HashSize + entryBytes.Length];
        previousHash.CopyTo(buffer, 0);
        entryBytes.CopyTo(buffer, HashSize);
        return SHA256.HashData(buffer);
    }

    private static long ParseSegmentName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (stem.Length != 20 || !long.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out var position) || position < 1)
        {
            throw new LogCorruptedException($"'{fileName}' is not a valid segment name.");
        }

        return position;
    }

    private static void Truncate(string path, long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.SetLength(length);
        DurableSync.Flush(stream);
    }

    private static FileStream OpenForReading(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 64 * 1024);

    private sealed record Segment(string Path, long FirstPosition);

    private sealed record BlockLocation(int SegmentIndex, long Offset, long FirstPosition, int Count, long Term, byte[] LastHash)
    {
        public long LastPositionInBlock => FirstPosition + Count - 1;
    }

    private sealed record ParsedEntry(LogEntry Entry, byte[] ChainHash);
}
