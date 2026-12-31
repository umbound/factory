using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Factory.Core.Storage;

/// <summary>
/// SQLite database store for the software factory (<c>factory.db</c>): machine identity/role,
/// <c>factory_events</c> ledger, and <c>factory_leases</c>.
/// </summary>
public static class FactoryDatabase
{
    private static readonly Migration[] Migrations =
    [
        new(1, "001_machine_role", """
            CREATE TABLE IF NOT EXISTS local_machine (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                machine_id TEXT NOT NULL,
                event_seq INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS machine_role (
                machine_id TEXT PRIMARY KEY,
                role TEXT NOT NULL CHECK (role IN ('personal', 'factory')),
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS machine_tools (
                machine_id TEXT NOT NULL,
                tool_id TEXT NOT NULL,
                present INTEGER NOT NULL CHECK (present IN (0, 1)),
                observed_at TEXT NOT NULL,
                PRIMARY KEY (machine_id, tool_id)
            );
            """),
        new(2, "002_factory_events", """
            CREATE TABLE IF NOT EXISTS factory_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                stream TEXT NOT NULL,
                seq INTEGER NOT NULL,
                kind TEXT NOT NULL,
                actor TEXT NOT NULL,
                payload TEXT NOT NULL,
                idempotency_key TEXT NOT NULL,
                at TEXT NOT NULL,
                UNIQUE(stream, seq),
                UNIQUE(idempotency_key)
            );
            CREATE INDEX IF NOT EXISTS idx_factory_events_stream ON factory_events(stream, seq);
            CREATE TABLE IF NOT EXISTS factory_leases (
                lease_id TEXT PRIMARY KEY,
                bot_id TEXT NOT NULL,
                repository TEXT NOT NULL,
                target TEXT NOT NULL,
                work_item_id TEXT NOT NULL,
                acquired_at TEXT NOT NULL,
                heartbeat_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                released_at TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_factory_leases_active ON factory_leases(bot_id, repository, expires_at) WHERE released_at IS NULL;
            """),
    ];

    /// <summary>Opens a WAL SQLite database, applies pending schema migrations, and returns ownership to the caller.</summary>
    public static SqliteConnection Open(string path, TimeProvider? clock = null)
    {
        var connection = Connect(path);
        try
        {
            _ = Migrate(connection, clock ?? TimeProvider.System);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Applies all pending migrations to <paramref name="path"/> and returns how many ran.</summary>
    public static int Migrate(string path, TimeProvider? clock = null)
    {
        using var connection = Connect(path);
        return Migrate(connection, clock ?? TimeProvider.System);
    }

    /// <summary>Opens a WAL SQLite database without applying migrations.</summary>
    public static SqliteConnection Connect(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 10 }.ToString());
        try
        {
            connection.Open();
            using var setup = connection.CreateCommand();
            setup.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=10000; PRAGMA foreign_keys=ON; PRAGMA synchronous=NORMAL;";
            _ = setup.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Migration SQL strings are static compile-time constants defined in Migrations.")]
    private static int Migrate(SqliteConnection connection, TimeProvider clock)
    {
        using var history = connection.CreateCommand();
        history.CommandText = """
            CREATE TABLE IF NOT EXISTS factory_schema_migrations (
                version INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                applied_at TEXT NOT NULL
            );
            """;
        _ = history.ExecuteNonQuery();

        var applied = new Dictionary<int, string>();
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT version, name FROM factory_schema_migrations ORDER BY version";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                applied[reader.GetInt32(0)] = reader.GetString(1);
            }
        }

        var ran = 0;
        foreach (var migration in Migrations)
        {
            if (applied.TryGetValue(migration.Version, out var existing))
            {
                if (!string.Equals(existing, migration.Name, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Migration {migration.Version} is recorded as '{existing}', expected '{migration.Name}'."));
                }

                continue;
            }

            using var tx = connection.BeginTransaction();
            using (var exec = connection.CreateCommand())
            {
                exec.Transaction = tx;
                exec.CommandText = migration.Sql;
                _ = exec.ExecuteNonQuery();
            }

            using (var record = connection.CreateCommand())
            {
                record.Transaction = tx;
                record.CommandText = "INSERT INTO factory_schema_migrations(version, name, applied_at) VALUES ($version, $name, $at)";
                _ = record.Parameters.AddWithValue("$version", migration.Version);
                _ = record.Parameters.AddWithValue("$name", migration.Name);
                _ = record.Parameters.AddWithValue("$at", clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
                _ = record.ExecuteNonQuery();
            }

            tx.Commit();
            ran++;
        }

        return ran;
    }

    private sealed record Migration(int Version, string Name, string Sql);
}
