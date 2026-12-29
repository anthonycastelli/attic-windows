using System.Text.Json;
using System.Text.Json.Nodes;
using Attic.Core.Api;

namespace Attic.Core;

/// <summary>The app's settings, in a JSON file in its data folder.</summary>
public sealed class Settings
{
    private readonly string path;
    private readonly Lock gate = new();
    private readonly JsonObject values;

    public Settings(string directory)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "settings.json");
        values = Read(path);
    }

    private static JsonObject Read(string path)
    {
        try { return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject saved ? saved : []; }
        catch (JsonException) { return []; }
    }

    public T? Get<T>(string key)
    {
        lock (gate)
        {
            try { return values[key] is { } node ? node.Deserialize<T>(AtticJson.Options) : default; }
            catch (JsonException) { return default; }
        }
    }

    public void Set<T>(string key, T? value)
    {
        lock (gate)
        {
            if (value is null) values.Remove(key);
            else values[key] = JsonSerializer.SerializeToNode(value, AtticJson.Options);
            var temporary = path + ".new";
            File.WriteAllText(temporary, values.ToJsonString());
            File.Move(temporary, path, overwrite: true);
        }
    }
}
