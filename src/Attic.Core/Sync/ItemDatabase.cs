using System.Globalization;
using Attic.Core.Api;
using Microsoft.Data.Sqlite;

namespace Attic.Core.Sync;

/// <summary>What this PC last agreed with the server about an item. ContentVersion is the
/// version the local content is based on, so it stays old while an edit here is waiting.</summary>
public sealed record ItemRecord(
    Guid ID,
    Guid? ParentID,
    Guid SpaceID,
    string Name,
    string LocalName,
    ItemKind Kind,
    long Size,
    long ContentVersion,
    long MetadataVersion,
    string? ContentHash)
{
    public static ItemRecord From(ItemDTO item, string localName) => new(
        item.ID, item.ParentID, item.SpaceID, item.Name, localName, item.Kind, item.Size, item.ContentVersion, item.MetadataVersion, item.ContentHash);
}

/// <summary>Every synced item and the change-feed position, in SQLite. Safe to use from several threads.</summary>
public sealed class ItemDatabase : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly Lock gate = new();

    public ItemDatabase(string path)
    {
        connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        Run("PRAGMA journal_mode = WAL");
        Run("""
            CREATE TABLE IF NOT EXISTS items (
                id TEXT PRIMARY KEY, parent TEXT, space TEXT NOT NULL, name TEXT NOT NULL, local_name TEXT NOT NULL,
                local_key TEXT NOT NULL, kind INTEGER NOT NULL, size INTEGER NOT NULL, content INTEGER NOT NULL,
                metadata INTEGER NOT NULL, hash TEXT);
            CREATE INDEX IF NOT EXISTS items_parent ON items (parent, local_key);
            CREATE TABLE IF NOT EXISTS state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS refresh (id TEXT PRIMARY KEY);
            """);
    }

    /// <summary>Where the change feed was read up to; null before the first full listing.</summary>
    public long? Anchor
    {
        get => long.TryParse(State("anchor"), out var value) ? value : null;
        set => SetState("anchor", value?.ToString(CultureInfo.InvariantCulture));
    }

    public string? State(string key) => Query("SELECT value FROM state WHERE key = $key", reader => reader.GetString(0), ("$key", key)).FirstOrDefault();

    public void SetState(string key, string? value)
    {
        if (value is null) Run("DELETE FROM state WHERE key = $key", ("$key", key));
        else Run("INSERT OR REPLACE INTO state (key, value) VALUES ($key, $value)", ("$key", key), ("$value", value));
    }

    public ItemRecord? Get(Guid id) => Query("SELECT * FROM items WHERE id = $id", Read, ("$id", Text(id))).FirstOrDefault();

    public List<ItemRecord> Children(Guid parent) => Query("SELECT * FROM items WHERE parent = $parent", Read, ("$parent", Text(parent)));

    public ItemRecord? Child(Guid parent, string localName) =>
        Query("SELECT * FROM items WHERE parent = $parent AND local_key = $key", Read, ("$parent", Text(parent)), ("$key", Key(localName))).FirstOrDefault();

    public List<Guid> AllIDs() => Query("SELECT id FROM items", reader => Guid.Parse(reader.GetString(0)));

    public int Count => Query("SELECT COUNT(*) FROM items", reader => reader.GetInt32(0))[0];

    public void Save(ItemRecord item) => Run(
        "INSERT OR REPLACE INTO items VALUES ($id, $parent, $space, $name, $local, $key, $kind, $size, $content, $metadata, $hash)",
        ("$id", Text(item.ID)), ("$parent", item.ParentID is { } parent ? Text(parent) : null), ("$space", Text(item.SpaceID)),
        ("$name", item.Name), ("$local", item.LocalName), ("$key", Key(item.LocalName)), ("$kind", (int)item.Kind), ("$size", item.Size),
        ("$content", item.ContentVersion), ("$metadata", item.MetadataVersion), ("$hash", item.ContentHash));

    /// <summary>Forgets an item and everything in it.</summary>
    public void Remove(Guid id) => Run($"DELETE FROM items WHERE id IN ({Subtree} SELECT id FROM subtree)", ("$id", Text(id)));

    /// <summary>How many items there are in an item, itself included.</summary>
    public int CountSubtree(Guid id) => Query($"{Subtree} SELECT COUNT(*) FROM subtree", reader => reader.GetInt32(0), ("$id", Text(id)))[0];

    /// <summary>The item's local path, or null when it or a folder above it isn't known.</summary>
    public string? PathOf(Guid id)
    {
        var parts = new Stack<string>();
        var next = Get(id);
        // The limit only matters if a move left a loop behind.
        for (var depth = 0; next is not null && depth < 512; depth++)
        {
            if (next.ParentID is not { } parent) return string.Join('/', parts);
            parts.Push(next.LocalName);
            next = Get(parent);
        }
        return null;
    }

    public ItemRecord? FindByPath(string path)
    {
        var item = Query("SELECT * FROM items WHERE parent IS NULL", Read).FirstOrDefault();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (item is null) return null;
            item = Child(item.ID, part);
        }
        return item;
    }

    /// <summary>Items whose newer version couldn't be applied yet, such as a file in use.</summary>
    public void MarkForRefresh(Guid id) => Run("INSERT OR IGNORE INTO refresh (id) VALUES ($id)", ("$id", Text(id)));
    public void DoneRefreshing(Guid id) => Run("DELETE FROM refresh WHERE id = $id", ("$id", Text(id)));
    public List<Guid> WaitingForRefresh() => Query("SELECT id FROM refresh", reader => Guid.Parse(reader.GetString(0)));

    /// <summary>Forgets everything, as for another account.</summary>
    public void Clear() => Run("DELETE FROM items; DELETE FROM state; DELETE FROM refresh");

    public void Dispose()
    {
        lock (gate) connection.Dispose();
    }

    private const string Subtree =
        "WITH RECURSIVE subtree(id) AS (SELECT id FROM items WHERE id = $id UNION SELECT items.id FROM items JOIN subtree ON items.parent = subtree.id)";

    private static string Text(Guid id) => id.ToString("D");
    // SQLite's own NOCASE only folds ASCII; Windows ignores case in every script.
    private static string Key(string name) => name.ToUpperInvariant();

    private static ItemRecord Read(SqliteDataReader row) => new(
        Guid.Parse(row.GetString(0)), row.IsDBNull(1) ? null : Guid.Parse(row.GetString(1)), Guid.Parse(row.GetString(2)),
        row.GetString(3), row.GetString(4), (ItemKind)row.GetInt32(6), row.GetInt64(7), row.GetInt64(8), row.GetInt64(9),
        row.IsDBNull(10) ? null : row.GetString(10));

    private SqliteCommand Command(string sql, (string, object?)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private void Run(string sql, params (string, object?)[] values)
    {
        lock (gate)
        {
            using var command = Command(sql, values);
            command.ExecuteNonQuery();
        }
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string, object?)[] values)
    {
        lock (gate)
        {
            using var command = Command(sql, values);
            using var reader = command.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read()) rows.Add(read(reader));
            return rows;
        }
    }
}
