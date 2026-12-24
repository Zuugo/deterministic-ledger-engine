using Ledger.Domain.Execution;
using Ledger.Domain.Log;
using Ledger.Domain.Values;

namespace Ledger.Infrastructure.Encoding;

/// <summary>
/// The one binary format for everything the engine stores. Each value has exactly
/// one encoding (fixed-width little-endian numbers, length-prefixed UTF-8 strings,
/// integer minor units), so the same data always produces the same bytes and the
/// same hashes. Never change an existing layout; add a new kind or format version instead.
/// </summary>
internal static class LedgerCodec
{
    private const byte TransferKind = 1;
    private const byte UpgradeRulesKind = 2;
    private const byte SucceededKind = 1;
    private const byte RejectedKind = 2;

    public static byte[] Encode(LogEntry entry) => Encode(writer => WriteEntry(writer, entry));

    public static LogEntry DecodeEntry(byte[] bytes) => Decode(bytes, ReadEntry);

    public static byte[] Encode(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, new System.Text.UTF8Encoding(false), leaveOpen: true))
        {
            write(writer);
        }

        return stream.ToArray();
    }

    public static T Decode<T>(byte[] bytes, Func<BinaryReader, T> read)
    {
        using var reader = new BinaryReader(new MemoryStream(bytes, writable: false), new System.Text.UTF8Encoding(false, true));
        var value = read(reader);
        if (reader.BaseStream.Position != bytes.Length)
        {
            throw new InvalidDataException("Unexpected bytes after the encoded value.");
        }

        return value;
    }

    public static void WriteEntry(BinaryWriter writer, LogEntry entry)
    {
        writer.Write(entry.Position);
        writer.Write(entry.TimestampMs);
        switch (entry.Command)
        {
            case TransferCommand transfer:
                writer.Write(TransferKind);
                WriteTransfer(writer, transfer);
                break;
            case UpgradeRulesCommand upgrade:
                writer.Write(UpgradeRulesKind);
                writer.Write(upgrade.Version);
                break;
            default:
                throw new NotSupportedException($"No encoding for command {entry.Command.GetType().Name}.");
        }
    }

    public static LogEntry ReadEntry(BinaryReader reader)
    {
        var position = reader.ReadInt64();
        var timestampMs = reader.ReadInt64();
        Command command = reader.ReadByte() switch
        {
            TransferKind => ReadTransfer(reader),
            UpgradeRulesKind => new UpgradeRulesCommand(reader.ReadInt32()),
            var kind => throw new InvalidDataException($"Unknown command kind {kind}."),
        };

        return new LogEntry(position, timestampMs, command);
    }

    public static void WriteTransfer(BinaryWriter writer, TransferCommand transfer)
    {
        writer.Write(transfer.TransactionId.Value);
        writer.Write(transfer.From.Value);
        writer.Write(transfer.To.Value);
        WriteMoney(writer, transfer.Amount);
        writer.Write(transfer.CreatedAtMs);
    }

    public static TransferCommand ReadTransfer(BinaryReader reader)
    {
        var transactionId = new TransactionId(reader.ReadString());
        var from = new AccountId(reader.ReadString());
        var to = new AccountId(reader.ReadString());
        var amount = ReadMoney(reader);
        var createdAtMs = reader.ReadInt64();
        return new TransferCommand(transactionId, from, to, amount, createdAtMs);
    }

    public static void WriteMoney(BinaryWriter writer, Money money)
    {
        writer.Write(money.Currency.Code);
        writer.Write((byte)money.Currency.MinorUnits);
        writer.Write(money.Minor);
    }

    public static Money ReadMoney(BinaryReader reader)
    {
        var code = reader.ReadString();
        var minorUnits = reader.ReadByte();
        var minor = reader.ReadInt64();
        return new Money(minor, new Currency(code, minorUnits));
    }

    /// <summary>Only outcomes a transaction ID can be bound to are stored: successes and rejections.</summary>
    public static void WriteOutcome(BinaryWriter writer, Outcome outcome)
    {
        switch (outcome)
        {
            case Succeeded succeeded:
                writer.Write(SucceededKind);
                writer.Write(succeeded.Position);
                writer.Write(succeeded.Postings.Count);
                foreach (var posting in succeeded.Postings)
                {
                    writer.Write(posting.Account.Value);
                    WriteMoney(writer, posting.Delta);
                }

                break;
            case Rejected rejected:
                writer.Write(RejectedKind);
                writer.Write(rejected.Position);
                writer.Write((int)rejected.Code);
                break;
            default:
                throw new NotSupportedException($"Outcome {outcome.GetType().Name} is never stored.");
        }
    }

    public static Outcome ReadOutcome(BinaryReader reader)
    {
        switch (reader.ReadByte())
        {
            case SucceededKind:
                var position = reader.ReadInt64();
                var count = reader.ReadInt32();
                var postings = new Posting[count];
                for (var i = 0; i < count; i++)
                {
                    var account = new AccountId(reader.ReadString());
                    postings[i] = new Posting(account, ReadMoney(reader));
                }

                return new Succeeded(position, postings);
            case RejectedKind:
                var rejectedAt = reader.ReadInt64();
                var code = (RejectionCode)reader.ReadInt32();
                if (!Enum.IsDefined(code))
                {
                    throw new InvalidDataException($"Unknown rejection code {(int)code}.");
                }

                return new Rejected(rejectedAt, code);
            case var kind:
                throw new InvalidDataException($"Unknown outcome kind {kind}.");
        }
    }
}
