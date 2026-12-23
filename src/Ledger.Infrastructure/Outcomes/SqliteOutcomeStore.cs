using System.Diagnostics.CodeAnalysis;
using Ledger.Application.Ports;
using Ledger.Domain.Execution;
using Ledger.Domain.Values;
using Ledger.Infrastructure.Encoding;
using Microsoft.Data.Sqlite;

namespace Ledger.Infrastructure.Outcomes;

/// <summary>
/// The outcome store in a single SQLite file. Every commit is fully synced
/// (including F_FULLFSYNC on macOS), so once <see cref="RecordedThrough"/> moves,
/// those outcomes survive a power cut.
/// </summary>
public sealed class SqliteOutcomeStore : IOutcomeStore, IDisposable
{
    private readonly Lock _lock = new();
    private readonly SqliteConnection _connection;
    private long _recordedThrough;

    public SqliteOutcomeStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        _connection.Open();

        Execute("""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = FULL;
            PRAGMA fullfsync = ON;
            PRAGMA checkpoint_fullfsync = ON;
            CREATE TABLE IF NOT EXISTS outcomes (
                tx_id    TEXT    NOT NULL PRIMARY KEY,
                position INTEGER NOT NULL,
                outcome  BLOB    NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS progress (
                id               INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                recorded_through INTEGER NOT NULL
            );
            INSERT OR IGNORE INTO progress (id, recorded_through) VALUES (1, 0);
            """);

        using var read = _connection.CreateCommand();
        read.CommandText = "SELECT recorded_through FROM progress WHERE id = 1;";
        _recordedThrough = (long)read.ExecuteScalar()!;
    }

    public long RecordedThrough
    {
        get
        {
            lock (_lock)
            {
                return _recordedThrough;
            }
        }
    }

    public void Record(long throughPosition, IReadOnlyList<OutcomeBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);

        lock (_lock)
        {
            using var transaction = _connection.BeginTransaction();

            using (var upsert = _connection.CreateCommand())
            {
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO outcomes (tx_id, position, outcome) VALUES ($id, $position, $outcome)
                    ON CONFLICT (tx_id) DO UPDATE SET position = excluded.position, outcome = excluded.outcome
                    WHERE excluded.position >= outcomes.position;
                    """;
                var id = upsert.Parameters.Add("$id", SqliteType.Text);
                var position = upsert.Parameters.Add("$position", SqliteType.Integer);
                var outcome = upsert.Parameters.Add("$outcome", SqliteType.Blob);

                foreach (var binding in bindings)
                {
                    id.Value = binding.TransactionId.Value;
                    position.Value = binding.Outcome.Position;
                    outcome.Value = LedgerCodec.Encode(writer => LedgerCodec.WriteOutcome(writer, binding.Outcome));
                    upsert.ExecuteNonQuery();
                }
            }

            using (var progress = _connection.CreateCommand())
            {
                progress.Transaction = transaction;
                progress.CommandText = "UPDATE progress SET recorded_through = MAX(recorded_through, $through) WHERE id = 1;";
                progress.Parameters.AddWithValue("$through", throughPosition);
                progress.ExecuteNonQuery();
            }

            transaction.Commit();
            _recordedThrough = Math.Max(_recordedThrough, throughPosition);
        }
    }

    public bool TryGet(TransactionId transactionId, [MaybeNullWhen(false)] out Outcome outcome)
    {
        ArgumentNullException.ThrowIfNull(transactionId);

        lock (_lock)
        {
            using var query = _connection.CreateCommand();
            query.CommandText = "SELECT outcome FROM outcomes WHERE tx_id = $id;";
            query.Parameters.AddWithValue("$id", transactionId.Value);

            if (query.ExecuteScalar() is byte[] bytes)
            {
                outcome = LedgerCodec.Decode(bytes, LedgerCodec.ReadOutcome);
                return true;
            }

            outcome = null;
            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _connection.Dispose();
        }
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
