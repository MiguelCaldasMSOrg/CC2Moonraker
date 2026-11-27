using System.Text.Json.Nodes;

namespace CC2Moonraker;

internal sealed class BridgeDatabase
{
    private readonly object sync = new();
    private readonly string filename;
    private JsonObject data;

    public BridgeDatabase(BridgeOptions options)
    {
        Directory.CreateDirectory(options.DataDirectory);
        filename = Path.Combine(options.DataDirectory, "database.json");
        data = File.Exists(filename) ? JsonData.ParseObject(File.ReadAllText(filename)) : new JsonObject
        {
            ["mainsail"] = new JsonObject(), ["maintenance"] = new JsonObject(), ["reminders"] = new JsonObject()
        };
    }

    public JsonArray Namespaces()
    {
        lock (sync) return new JsonArray(data.Select(entry => JsonValue.Create(entry.Key)).ToArray());
    }

    public JsonObject Get(string space, string? key)
    {
        Validate(space);
        lock (sync)
        {
            JsonNode? value = data[space];
            if (!data.ContainsKey(space)) throw new BridgeException(404, "Database namespace not found.");
            foreach (var part in Parts(key))
            {
                if (value is not JsonObject item || !item.ContainsKey(part))
                    throw new BridgeException(404, "Database key not found.");
                value = item[part];
            }
            return new JsonObject { ["namespace"] = space, ["key"] = key, ["value"] = value?.DeepClone() };
        }
    }

    public JsonObject Write(string space, string key, JsonNode? value, bool delete = false)
    {
        Validate(space);
        var parts = Parts(key);
        if (parts.Length == 0) throw new BridgeException(400, "Database writes require a key.");
        lock (sync)
        {
            var next = (JsonObject)data.DeepClone();
            if (next[space] is not JsonObject current)
            {
                if (delete) throw new BridgeException(404, "Database namespace not found.");
                current = new JsonObject();
                next[space] = current;
            }
            foreach (var part in parts[..^1])
            {
                if (current[part] is not JsonObject child)
                {
                    if (delete) throw new BridgeException(404, "Database key not found.");
                    child = new JsonObject();
                    current[part] = child;
                }
                current = child;
            }
            var name = parts[^1];
            if (delete && !current.ContainsKey(name)) throw new BridgeException(404, "Database key not found.");
            var returnedValue = delete ? current[name]?.DeepClone() : value?.DeepClone();
            if (delete) current.Remove(name);
            else current[name] = value?.DeepClone();
            var temporary = filename + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, next.ToJsonString());
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(temporary, filename, true);
                data = next;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return new JsonObject { ["namespace"] = space, ["key"] = key, ["value"] = returnedValue };
        }
    }

    private static void Validate(string space)
    {
        if (space.Length is 0 or > 100 || space.StartsWith('_') ||
            space.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
            throw new BridgeException(400, "Invalid database namespace.");
    }

    private static string[] Parts(string? key)
    {
        if (key is null) return [];
        var parts = key.Split('.');
        if (key.Length > 500 || parts.Any(part => part.Length == 0))
            throw new BridgeException(400, "Invalid database key.");
        return parts;
    }
}
