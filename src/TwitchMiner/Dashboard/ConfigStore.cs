using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TwitchMiner.Dashboard;

/// <summary>
/// Reads and rewrites a config.json for the dashboard. The miner picks the change up through its usual
/// file watcher. Comments in the file don't survive a rewrite (JSON has no place to keep them), so the
/// first rewrite of a session leaves a config.json.bak next to it.
/// </summary>
public static class ConfigStore
{
    private static readonly Lock WriteLock = new();
    private static readonly HashSet<string> BackedUp = [];

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonWriterOptions WriteOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep non-Latin text readable
    };

    public static JsonObject Read(string file)
    {
        var text = File.ReadAllText(file, Encoding.UTF8);
        return JsonNode.Parse(text, documentOptions: ReadOptions) as JsonObject
               ?? throw new InvalidDataException($"{file} is not a JSON object");
    }

    /// <summary>Loads the file, lets <paramref name="change"/> edit it, writes it back atomically.</summary>
    public static void Update(string file, Action<JsonObject> change)
    {
        lock (WriteLock)
        {
            var root = File.Exists(file) ? Read(file) : [];
            change(root);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (File.Exists(file) && BackedUp.Add(file))
                File.Copy(file, file + ".bak", overwrite: true);

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, WriteOptions))
                root.WriteTo(writer);
            buffer.WriteByte((byte)'\n');
            var temp = file + ".tmp";
            File.WriteAllBytes(temp, buffer.ToArray());
            File.Move(temp, file, overwrite: true);
        }
    }
}
