using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Ghpmv.Core.Import;

/// <summary>
/// Authoritative local resume state. Callers must hold an operation lease across load, remote
/// mutations, and save; SQLite transactions alone cannot serialize that entire operation.
/// </summary>
public static class ResumeStateStore
{
    public const string FileName = "resume-state.db";
    public const string LockFileName = "resume-state.lock";
    private const int SchemaVersion = 2;
    private static readonly string[] LogNames = [ImportLog.FileName, ProjectImportLog.FileName];

    internal static async Task PersistFailureAsync(Exception primary, Func<Task> saveAsync)
    {
        try
        {
            await saveAsync().ConfigureAwait(false);
        }
        catch (Exception persistenceFailure)
        {
            throw new AggregateException("The operation failed and its failure state could not be persisted.",
                primary, persistenceFailure);
        }
    }

    public static IDisposable AcquireOperationLease(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, LockFileName);
        try
        {
            // Keep the inode/path after release: deleting it can let a third process bypass a holder.
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception)
        {
            throw new IOException($"Cannot acquire resume operation lease '{path}'. Another import may be running.", exception);
        }
    }

    internal static async Task<string?> LoadAsync(string directory, string name, CancellationToken cancellationToken)
    {
        if (!await EnsureCreatedAsync(directory, createEmpty: false, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        var snapshots = ReadSnapshots(directory, recover: true, selectedName: null, cancellationToken);
        return snapshots.SingleOrDefault(snapshot => snapshot.Name == name)?.Json;
    }

    internal static Task SaveAsync(string directory, string name, string json, CancellationToken cancellationToken) =>
        CommitAsync(directory, name, transaction => name == ImportLog.FileName
            ? ItemCheckpoints.Replace(transaction, json, cancellationToken)
            : (json, 0), cancellationToken);

    internal static Task SaveCheckpointAsync(string directory, ImportLog log, Action<ItemCheckpoints> write,
        CancellationToken cancellationToken) =>
        CommitAsync(directory, ImportLog.FileName, transaction =>
        {
            using var entries = new ItemCheckpoints(transaction);
            write(entries);
            return ItemCheckpoints.Header(log);
        }, cancellationToken);

    private static async Task CommitAsync(string directory, string name,
        Func<SqliteTransaction, (string Json, int Count)> write, CancellationToken cancellationToken)
    {
        await EnsureCreatedAsync(directory, createEmpty: true, cancellationToken).ConfigureAwait(false);
        Execute(directory, readOnly: false, "committing-resume-database", connection =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction();
            var (json, count) = write(transaction);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO resume_logs (name, payload, revision, entry_count) VALUES ($name, $payload, 1, $count)
                ON CONFLICT(name) DO UPDATE SET payload = excluded.payload, revision = revision + 1,
                    entry_count = excluded.entry_count;
                """;
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue("$payload", json);
            command.Parameters.AddWithValue("$count", count);
            command.ExecuteNonQuery();
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            return true;
        }, cancellationToken);
    }

    /// <summary>Reads a consistent committed snapshot without creating, migrating, or changing the database.</summary>
    public static IReadOnlyList<ResumeStateSnapshot> ReadSnapshots(string directory, CancellationToken cancellationToken = default) =>
        ReadSnapshots(directory, recover: false, selectedName: null, cancellationToken);

    /// <summary>
    /// Reads only the selected diagnostic log. Unlike import loads, unrelated payloads are not
    /// validated; database schema checks and read-only access still apply.
    /// </summary>
    public static ResumeStateSnapshot? ReadSnapshot(
        string directory, string name, CancellationToken cancellationToken = default)
    {
        if (!LogNames.Contains(name, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Unknown resume log '{name}'.", nameof(name));
        }
        return ReadSnapshots(directory, recover: false, name, cancellationToken).SingleOrDefault();
    }

    private static List<ResumeStateSnapshot> ReadSnapshots(
        string directory, bool recover, string? selectedName, CancellationToken cancellationToken) =>
        Execute(directory, readOnly: !recover, "reading-resume-database", connection =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // An offline reader can race an upgrade. Pin the schema and data to the same snapshot.
            var version = ReadVersion(command);
            command.CommandText = (version == 1
                ? "SELECT name, payload, revision, 0 FROM resume_logs"
                : "SELECT name, payload, revision, entry_count FROM resume_logs")
                + (selectedName is null ? " ORDER BY name;" : " WHERE name = $name;");
            if (selectedName is not null)
            {
                command.Parameters.AddWithValue("$name", selectedName);
            }
            var snapshots = new List<ResumeStateSnapshot>();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = reader.GetString(0);
                    var json = reader.GetString(1);
                    if (version == SchemaVersion && name == ImportLog.FileName)
                    {
                        json = ItemCheckpoints.Read(transaction, json, reader.GetInt64(3), cancellationToken);
                    }
                    Validate(name, json);
                    snapshots.Add(new(name, json, reader.GetInt64(2)));
                }
            }
            if (version == SchemaVersion && selectedName != ProjectImportLog.FileName
                && !snapshots.Exists(snapshot => snapshot.Name == ImportLog.FileName))
            {
                command.CommandText = "SELECT 1 FROM item_entries LIMIT 1;";
                if (command.ExecuteScalar() is not null)
                {
                    throw new InvalidDataException("Item checkpoints exist without an Import log header.");
                }
            }
            return snapshots;
        }, cancellationToken);

    private static async Task<bool> EnsureCreatedAsync(string directory, bool createEmpty, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        cancellationToken.ThrowIfCancellationRequested();
        var path = Path.Combine(directory, FileName);
        if (Exists(path))
        {
            // The subsequent database read/write validates the schema; never inspect legacy JSON here.
            return true;
        }

        var legacy = new List<(string Name, string Json)>();
        foreach (var name in LogNames)
        {
            var json = await ReadLegacyAsync(Path.Combine(directory, name), cancellationToken).ConfigureAwait(false);
            if (json is not null)
            {
                Validate(name, json);
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty("resumeState", out _))
                {
                    throw new InvalidDataException($"'{name}' is a diagnostic export, not a legacy resume log. Restore {FileName}; refusing to resume from a projection.");
                }
                legacy.Add((name, json));
            }
            else if (Directory.Exists(directory)
                && (Exists(Path.Combine(directory, name + ".bak"))
                    || Directory.EnumerateFiles(directory, name + ".*.tmp").Any()))
            {
                throw new InvalidDataException($"'{name}' is missing but recovery artifacts remain. Reconcile them before initializing {FileName}.");
            }
        }
        if (!createEmpty && legacy.Count == 0)
        {
            return false;
        }

        Directory.CreateDirectory(directory);
        // Publish an initialized database only after its entire legacy migration commits.
        // This unique file is used only for initial adoption, never for checkpoint writes.
        var temporary = path + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            using (var connection = Open(temporary, SqliteOpenMode.ReadWriteCreate))
            {
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    CREATE TABLE resume_logs (
                        name TEXT PRIMARY KEY NOT NULL,
                        payload TEXT NOT NULL,
                        revision INTEGER NOT NULL CHECK (revision > 0)
                    );
                    PRAGMA user_version = 1;
                    """;
                command.ExecuteNonQuery();
                foreach (var (name, json) in legacy)
                {
                    command.Parameters.Clear();
                    command.CommandText = "INSERT INTO resume_logs VALUES ($name, $payload, 1);";
                    command.Parameters.AddWithValue("$name", name);
                    command.Parameters.AddWithValue("$payload", json);
                    command.ExecuteNonQuery();
                }
                Upgrade(transaction, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
            }
            File.Move(temporary, path);
        }
        catch (SqliteException exception)
        {
            throw Failure(path, "initializing-resume-database", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ResumeLogSaveFailure.Attach(exception, new()
            {
                Stage = "initializing-resume-database",
                LogPath = Path.GetFullPath(path),
                TemporaryPath = Path.GetFullPath(temporary),
                ExecutingProcessId = Environment.ProcessId,
            });
            throw;
        }
        return true;
    }

    private static void Upgrade(SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name, payload, revision FROM resume_logs;";
        string? items = null;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var name = reader.GetString(0);
                var json = reader.GetString(1);
                Validate(name, json);
                if (name == ImportLog.FileName)
                {
                    items = json;
                }
            }
        }
        command.CommandText = """
            ALTER TABLE resume_logs ADD COLUMN entry_count INTEGER NOT NULL DEFAULT 0;
            CREATE TABLE draft_baselines (id TEXT PRIMARY KEY NOT NULL, payload TEXT NOT NULL);
            CREATE TABLE item_entries (
                section TEXT NOT NULL, key TEXT NOT NULL, payload TEXT NOT NULL,
                baseline_id TEXT REFERENCES draft_baselines(id),
                PRIMARY KEY (section, key)
            ) WITHOUT ROWID;
            CREATE INDEX pending_baselines ON item_entries(baseline_id) WHERE baseline_id IS NOT NULL;
            PRAGMA user_version = 2;
            """;
        command.ExecuteNonQuery();
        if (items is not null)
        {
            var (header, count) = ItemCheckpoints.Replace(transaction, items, cancellationToken);
            Validate(ImportLog.FileName, ItemCheckpoints.Read(transaction, header, count, cancellationToken));
            command.CommandText = "UPDATE resume_logs SET payload=$header, entry_count=$count WHERE name=$name;";
            command.Parameters.AddWithValue("$header", header);
            command.Parameters.AddWithValue("$count", count);
            command.Parameters.AddWithValue("$name", ImportLog.FileName);
            command.ExecuteNonQuery();
        }
    }

    private static int ReadVersion(SqliteCommand command)
    {
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version is not (1 or SchemaVersion))
        {
            throw new InvalidDataException($"'{command.Connection!.DataSource}' has an unsupported or incomplete schema. Refusing JSON fallback.");
        }
        return version;
    }

    private static T Execute<T>(string directory, bool readOnly, string stage,
        Func<SqliteConnection, T> action, CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(Path.Combine(directory, FileName));
        try
        {
            using var connection = Open(path, readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode;";
            if (!string.Equals(command.ExecuteScalar()?.ToString(), "delete", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"'{path}' uses an unsupported journal mode; expected DELETE.");
            }
            if (!readOnly && ReadVersion(command) == 1)
            {
                using var transaction = connection.BeginTransaction();
                Upgrade(transaction, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
            }
            return action(connection);
        }
        catch (SqliteException exception)
        {
            throw Failure(path, stage, exception);
        }
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 2,
        }.ToString());
        try
        {
            connection.Open();
            if (mode != SqliteOpenMode.ReadOnly)
            {
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA synchronous = FULL;";
                command.ExecuteNonQuery();
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static IOException Failure(string path, string stage, SqliteException cause)
    {
        var exception = new IOException(
            $"Resume database operation failed for '{path}' (SQLite {cause.SqliteErrorCode}/{cause.SqliteExtendedErrorCode}). "
            + "Do not delete the database or resume from JSON exports. " + cause.Message, cause);
        ResumeLogSaveFailure.Attach(exception, new()
        {
            Stage = stage,
            LogPath = path,
            ExecutingProcessId = Environment.ProcessId,
        });
        return exception;
    }

    private static bool Exists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static async Task<string?> ReadLegacyAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void Validate(string name, string json)
    {
        if (name == ImportLog.FileName)
        {
            _ = ImportLog.Deserialize(json);
        }
        else if (name == ProjectImportLog.FileName)
        {
            _ = ProjectImportLog.Deserialize(json);
        }
        else
        {
            throw new InvalidDataException($"Unknown resume log '{name}'.");
        }
    }
}

public sealed record ResumeStateSnapshot(string Name, string Json, long Revision)
{
    public string ToDiagnosticJson()
    {
        try
        {
            var root = JsonNode.Parse(Json)!.AsObject();
            root["resumeState"] = new JsonObject
            {
                ["source"] = ResumeStateStore.FileName,
                ["revision"] = Revision,
                ["generatedAt"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["diagnosticOnly"] = true,
            };
            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException($"'{Name}' cannot be projected as diagnostic JSON: {exception.Message}", exception);
        }
    }
}
