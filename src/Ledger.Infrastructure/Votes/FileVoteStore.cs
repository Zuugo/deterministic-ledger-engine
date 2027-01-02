using System.Buffers.Binary;
using System.Security.Cryptography;
using Ledger.Application.Ports;
using Ledger.Infrastructure.Durability;

namespace Ledger.Infrastructure.Votes;

/// <summary>
/// The vote file, one per replica:
/// <code>
/// "LVOT" | format version (1 byte) | term (int64) | has vote (1 byte) | voted for (int32)
/// checksum: SHA-256 of everything above (32 bytes)
/// </code>
/// Saves are atomic, like snapshots: write a temp file, sync it, rename it into place,
/// sync the folder. A crash leaves either the old file or the new one. A damaged file,
/// or one in a format this build does not know, stops the replica from starting.
/// The store also refuses what correct Raft never does: moving the term backwards,
/// or changing a vote within a term.
/// </summary>
public sealed class FileVoteStore : IVoteStore
{
    public const string FileName = "vote";

    private const string TempFileName = "vote.tmp";
    private const byte FormatVersion = 1;
    private const int BodySize = 18;
    private const int HashSize = 32;

    private static readonly byte[] Magic = "LVOT"u8.ToArray();

    private readonly Lock _lock = new();
    private readonly string _directory;
    private readonly string _path;
    private SavedVote _saved;
    private bool _failed;

    public FileVoteStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, FileName);

        // A temp file is a save that never finished. Its vote was never sent, because
        // votes go out only after the rename, so it is safe to throw away.
        File.Delete(Path.Combine(_directory, TempFileName));
        _saved = Read(_path);
    }

    public SavedVote Load()
    {
        lock (_lock)
        {
            return _saved;
        }
    }

    public void Save(SavedVote vote)
    {
        ArgumentNullException.ThrowIfNull(vote);
        ArgumentOutOfRangeException.ThrowIfNegative(vote.Term);
        if (vote.VotedFor is int candidate && (candidate < 0 || vote.Term == 0))
        {
            throw new ArgumentException("A vote is for a replica ID of 0 or more, in a term of 1 or more.", nameof(vote));
        }

        lock (_lock)
        {
            if (_failed)
            {
                throw new InvalidOperationException("An earlier save failed. Restart the replica to recover from what is on disk.");
            }

            if (vote.Term < _saved.Term)
            {
                throw new InvalidOperationException($"Term {vote.Term} is older than the saved term {_saved.Term}.");
            }

            if (vote.Term == _saved.Term && _saved.VotedFor is not null && vote.VotedFor != _saved.VotedFor)
            {
                throw new InvalidOperationException(
                    $"This replica already voted for {_saved.VotedFor} in term {vote.Term}; a vote cannot change within a term.");
            }

            if (vote == _saved)
            {
                return;
            }

            var tempPath = Path.Combine(_directory, TempFileName);
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0))
                {
                    stream.Write(Encode(vote));
                    DurableSync.Flush(stream);
                }

                File.Move(tempPath, _path, overwrite: true);
                DurableSync.FlushDirectory(_directory);
            }
            catch
            {
                // Which file survives a crash now is unknown; only a restart can tell.
                _failed = true;
                throw;
            }

            _saved = vote;
        }
    }

    private static byte[] Encode(SavedVote vote)
    {
        var bytes = new byte[BodySize + HashSize];
        Magic.CopyTo(bytes, 0);
        bytes[4] = FormatVersion;
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(5), vote.Term);
        bytes[13] = vote.VotedFor is null ? (byte)0 : (byte)1;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), vote.VotedFor ?? 0);
        SHA256.HashData(bytes.AsSpan(0, BodySize), bytes.AsSpan(BodySize));
        return bytes;
    }

    private static SavedVote Read(string path)
    {
        if (!File.Exists(path))
        {
            return SavedVote.None;
        }

        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= Magic.Length + 1 && bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic) && bytes[4] != FormatVersion)
        {
            throw new VoteFileCorruptedException($"The vote file {path} uses format {bytes[4]}, which this build cannot read.");
        }

        if (bytes.Length != BodySize + HashSize
            || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic)
            || !SHA256.HashData(bytes.AsSpan(0, BodySize)).AsSpan().SequenceEqual(bytes.AsSpan(BodySize)))
        {
            throw new VoteFileCorruptedException($"The vote file {path} is damaged.");
        }

        var term = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(5));
        var hasVote = bytes[13];
        var votedFor = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(14));
        var impossible = term < 0
            || hasVote > 1
            || (hasVote == 1 && (votedFor < 0 || term == 0))
            || (hasVote == 0 && votedFor != 0);
        if (impossible)
        {
            throw new VoteFileCorruptedException($"The vote file {path} holds impossible values.");
        }

        return new SavedVote(term, hasVote == 1 ? votedFor : null);
    }
}
