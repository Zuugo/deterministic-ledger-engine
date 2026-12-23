using System.Globalization;
using System.Security.Cryptography;
using Ledger.Application.Ports;
using Ledger.Application.Snapshots;
using Ledger.Domain.Execution;
using Ledger.Infrastructure.Durability;
using Ledger.Infrastructure.Encoding;

namespace Ledger.Infrastructure.Snapshots;

/// <summary>
/// Snapshot files named by position. Each file is "LSNP", a format version, the
/// snapshot in canonical order, then a SHA-256 checksum of everything before it,
/// so two replicas at the same position write identical files. Saves are atomic:
/// write a temp file, sync it, rename it into place, then sync the folder.
/// </summary>
public sealed class FileSnapshotStore : ISnapshotStore
{
    private const byte FormatVersion = 1;
    private const int HashSize = 32;
    private const string Extension = ".snap";
    private const string TempExtension = ".snap.tmp";

    private static readonly byte[] Magic = "LSNP"u8.ToArray();

    private readonly string _directory;

    public FileSnapshotStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
    }

    public void Save(LedgerSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var name = snapshot.Position.ToString("D20", CultureInfo.InvariantCulture);
        var finalPath = Path.Combine(_directory, name + Extension);
        var tempPath = Path.Combine(_directory, name + TempExtension);

        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0))
        {
            stream.Write(Encode(snapshot));
            DurableSync.Flush(stream);
        }

        File.Move(tempPath, finalPath, overwrite: true);
        DurableSync.FlushDirectory(_directory);
    }

    public IEnumerable<LedgerSnapshot> ValidSnapshotsNewestFirst()
    {
        var files = Directory.GetFiles(_directory, "*" + Extension)
            .Where(path => path.EndsWith(Extension, StringComparison.Ordinal))
            .Select(path => (Path: path, Position: ParsePosition(path)))
            .Where(file => file.Position > 0)
            .OrderByDescending(file => file.Position)
            .ToList();

        foreach (var file in files)
        {
            if (TryRead(file.Path, file.Position, out var snapshot))
            {
                yield return snapshot;
            }
        }
    }

    internal static byte[] Encode(LedgerSnapshot snapshot)
    {
        var body = LedgerCodec.Encode(writer =>
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(snapshot.Position);
            writer.Write(snapshot.TimestampMs);
            writer.Write(snapshot.RuleVersion);
            writer.Write(snapshot.LogHash);

            var balances = snapshot.Balances
                .OrderBy(b => b.Account)
                .ThenBy(b => b.Balance.Currency.Code, StringComparer.Ordinal)
                .ToList();
            writer.Write(balances.Count);
            foreach (var balance in balances)
            {
                writer.Write(balance.Account.Value);
                LedgerCodec.WriteMoney(writer, balance.Balance);
            }

            var window = snapshot.IdWindow.OrderBy(e => e.Command.TransactionId).ToList();
            writer.Write(window.Count);
            foreach (var entry in window)
            {
                LedgerCodec.WriteTransfer(writer, entry.Command);
                LedgerCodec.WriteOutcome(writer, entry.Outcome);
                writer.Write(entry.ExpiresAtMs);
            }
        });

        return [.. body, .. SHA256.HashData(body)];
    }

    private static bool TryRead(string path, long expectedPosition, out LedgerSnapshot snapshot)
    {
        snapshot = null!;
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (IOException)
        {
            return false;
        }

        if (bytes.Length < Magic.Length + 1 + HashSize)
        {
            return false;
        }

        var body = bytes.AsSpan(0, bytes.Length - HashSize);
        if (!SHA256.HashData(body).AsSpan().SequenceEqual(bytes.AsSpan(bytes.Length - HashSize)))
        {
            return false;
        }

        try
        {
            snapshot = LedgerCodec.Decode(body.ToArray(), Decode);
            return snapshot.Position == expectedPosition;
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException or ArgumentException)
        {
            return false;
        }
    }

    private static LedgerSnapshot Decode(BinaryReader reader)
    {
        if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic) || reader.ReadByte() != FormatVersion)
        {
            throw new InvalidDataException("Not a snapshot this build can read.");
        }

        var position = reader.ReadInt64();
        var timestampMs = reader.ReadInt64();
        var ruleVersion = reader.ReadInt32();
        var logHash = reader.ReadString();

        var balances = new SnapshotBalance[reader.ReadInt32()];
        for (var i = 0; i < balances.Length; i++)
        {
            var account = new Ledger.Domain.Values.AccountId(reader.ReadString());
            balances[i] = new SnapshotBalance(account, LedgerCodec.ReadMoney(reader));
        }

        var window = new IdWindow.Entry[reader.ReadInt32()];
        for (var i = 0; i < window.Length; i++)
        {
            var command = LedgerCodec.ReadTransfer(reader);
            var outcome = LedgerCodec.ReadOutcome(reader);
            window[i] = new IdWindow.Entry(command, outcome, reader.ReadInt64());
        }

        return new LedgerSnapshot(position, timestampMs, ruleVersion, logHash, balances, window);
    }

    private static long ParsePosition(string path) =>
        long.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out var position)
            ? position
            : 0;
}
