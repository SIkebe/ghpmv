using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Data.Sqlite;

namespace Ghpmv.Core.Import;

/// <summary>One row per ImportLog dictionary entry. Only full saves and migration enumerate the log.</summary>
internal sealed class ItemCheckpoints(SqliteTransaction transaction) : IDisposable
{
    private static readonly string[] Sections =
        ["items", "itemStates", "pendingDrafts", "pendingContents", "statusUpdates", "pendingStatusUpdates"];
    private static ImportLogJsonContext Json => ImportLogJsonContext.Default;
    private readonly SqliteCommand command = transaction.Connection!.CreateCommand();

    public void Dispose() => command.Dispose();

    internal static (string Json, int Count) Header(ImportLog log)
    {
        var header = log with
        {
            Items = [], ItemStates = [], PendingDrafts = [], PendingContents = [],
            StatusUpdates = [], PendingStatusUpdates = [],
        };
        return (JsonSerializer.Serialize(header, Json.ImportLog),
            log.Items.Count + log.ItemStates.Count + log.PendingDrafts.Count + log.PendingContents.Count
            + log.StatusUpdates.Count + log.PendingStatusUpdates.Count);
    }

    internal void SaveItem(ImportLog log, string position, string stateKey, string? baselineId = null)
    {
        var draft = log.PendingDrafts.GetValueOrDefault(position);
        if (draft is not null && baselineId is not null)
        {
            // The first operation owns this run's baseline. Never replace a pending run's evidence.
            if (draft.OperationId == baselineId)
            {
                Reset("""
                    DELETE FROM draft_baselines WHERE NOT EXISTS
                        (SELECT 1 FROM item_entries WHERE baseline_id = draft_baselines.id);
                    INSERT INTO draft_baselines VALUES ($id, $payload);
                    """);
                command.Parameters.AddWithValue("$id", baselineId);
                command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(draft.ExistingItemIds, Json.StringArray));
                command.ExecuteNonQuery();
            }
            draft = draft with { ExistingItemIds = [] };
        }
        Set("pendingDrafts", position, draft, Json.PendingDraftOperation, baselineId);
        Set("pendingContents", position, log.PendingContents.GetValueOrDefault(position), Json.PendingContentOperation);
        Set("items", position, log.Items.GetValueOrDefault(position), Json.String);
        SaveState(log, stateKey);
    }

    internal void SaveState(ImportLog log, string stateKey) =>
        Set("itemStates", stateKey, log.ItemStates.GetValueOrDefault(stateKey), Json.ImportItemState);

    internal void SaveStatus(ImportLog log, string key)
    {
        Set("pendingStatusUpdates", key, log.PendingStatusUpdates.GetValueOrDefault(key), Json.PendingStatusUpdateOperation);
        Set("statusUpdates", key, log.StatusUpdates.GetValueOrDefault(key), Json.String);
    }

    private void Set<T>(string section, string key, T? value, JsonTypeInfo<T> type, string? baselineId = null) where T : class
    {
        if (value is not null)
        {
            Put(section, key, JsonSerializer.Serialize(value, type), baselineId);
            return;
        }
        Reset("DELETE FROM item_entries WHERE section=$section AND key=$key;");
        command.Parameters.AddWithValue("$section", section);
        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
    }

    private void Reset(string sql)
    {
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.Clear();
    }

    private void Put(string section, string key, string payload, string? baselineId = null)
    {
        Reset("""
            INSERT INTO item_entries VALUES ($section, $key, $payload, $baseline)
            ON CONFLICT(section, key) DO UPDATE SET payload=excluded.payload, baseline_id=excluded.baseline_id;
            """);
        command.Parameters.AddWithValue("$section", section);
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$payload", payload);
        command.Parameters.AddWithValue("$baseline", (object?)baselineId ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    internal static (string Json, int Count) Replace(SqliteTransaction transaction, string json, CancellationToken token)
    {
        using var entries = new ItemCheckpoints(transaction);
        entries.Reset("DELETE FROM item_entries; DELETE FROM draft_baselines;");
        entries.command.ExecuteNonQuery();
        using var document = JsonDocument.Parse(json);
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!Sections.Contains(property.Name, StringComparer.Ordinal))
            {
                property.WriteTo(writer);
            }
        }
        // Match ImportLog deserialization: the last section wins, then the last value for each key.
        var count = 0;
        foreach (var section in Sections)
        {
            if (!document.RootElement.TryGetProperty(section, out var map) || map.ValueKind == JsonValueKind.Null)
            {
                continue;
            }
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var entry in map.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                values[entry.Name] = entry.Value;
            }
            foreach (var (key, value) in values)
            {
                token.ThrowIfCancellationRequested();
                entries.Put(section, key, value.GetRawText());
                count++;
            }
        }
        writer.WriteEndObject();
        writer.Flush();
        return (Encoding.UTF8.GetString(buffer.WrittenSpan), count);
    }

    internal static string Read(SqliteTransaction transaction, string header, long count, CancellationToken token)
    {
        using var document = JsonDocument.Parse(header);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Invalid item checkpoint header.");
        }
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!Sections.Contains(property.Name, StringComparer.Ordinal))
            {
                property.WriteTo(writer);
            }
            else if (property.Value.ValueKind != JsonValueKind.Object || property.Value.EnumerateObject().Any())
            {
                throw new InvalidDataException($"Unexpected inline '{property.Name}' in item checkpoint header.");
            }
        }
        using var query = transaction.Connection!.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT section, key, e.payload, baseline_id, b.payload
            FROM item_entries e LEFT JOIN draft_baselines b ON b.id=e.baseline_id
            ORDER BY section, key;
            """;
        using var reader = query.ExecuteReader();
        var remaining = Sections.ToHashSet(StringComparer.Ordinal);
        string? section = null;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            count--;
            if (section != reader.GetString(0))
            {
                if (section is not null)
                {
                    writer.WriteEndObject();
                }
                section = reader.GetString(0);
                if (!remaining.Remove(section))
                {
                    throw new InvalidDataException($"Unknown item checkpoint section '{section}'.");
                }
                writer.WriteStartObject(section);
            }
            writer.WritePropertyName(reader.GetString(1));
            var payload = reader.GetString(2);
            if (reader.IsDBNull(3))
            {
                writer.WriteRawValue(payload);
            }
            else
            {
                if (section != "pendingDrafts" || reader.IsDBNull(4))
                {
                    throw new InvalidDataException("Invalid Draft baseline reference.");
                }
                var draft = JsonSerializer.Deserialize(payload, Json.PendingDraftOperation)
                    ?? throw new InvalidDataException("Missing pending Draft.");
                var ids = JsonSerializer.Deserialize(reader.GetString(4), Json.StringArray)
                    ?? throw new InvalidDataException("Missing Draft baseline.");
                JsonSerializer.Serialize(writer, draft with { ExistingItemIds = ids }, Json.PendingDraftOperation);
            }
        }
        if (count != 0)
        {
            throw new InvalidDataException("Incomplete item checkpoint. Refusing to resume.");
        }
        if (section is not null)
        {
            writer.WriteEndObject();
        }
        foreach (var empty in remaining)
        {
            writer.WriteStartObject(empty);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
