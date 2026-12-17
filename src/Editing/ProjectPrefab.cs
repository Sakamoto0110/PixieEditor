using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PixieEditor.Editing;

internal static class ProjectPrefab
{
    private const string Suffix = ".prefab.json";
    private const int MaxBytes = 128 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool IsPrefab(string path) => path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

    internal static string Save(string project, string name, string snapshot)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Contains('/') || name.Contains('\\'))
            throw new IOException("Enter a prefab name without a folder path.");
        var path = $"prefabs/{name}{Suffix}";
        var file = ProjectAssets.AssetFile(project, path, Suffix);
        var text = Normalize(snapshot);
        var folder = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".pixie-prefab-{Guid.NewGuid():N}.tmp");
        var ownsTemporary = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporary = true;
                stream.Write(Utf8.GetBytes(text));
            }
            try { File.Move(temporary, file); }
            catch (IOException error) when (File.Exists(file) || Directory.Exists(file))
            {
                throw new IOException($"The prefab name '{name}' is already in use.", error);
            }
            ownsTemporary = false;
        }
        finally { if (ownsTemporary) File.Delete(temporary); }
        ProjectAssets.NotifyChanged();
        return path;
    }

    internal static string Load(string project, string path, (double X, double Y)? placement = null)
    {
        if (!ProjectAssets.IsCatalogPath(path)) throw new IOException("Select a prefab in the project asset catalog.");
        var file = ProjectAssets.AssetFile(project, path, Suffix);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxBytes) throw new IOException("The prefab exceeds the scene fragment size limit.");
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
        try { return Normalize(reader.ReadToEnd(), placement); }
        catch (DecoderFallbackException error) { throw new IOException("The prefab must be UTF-8.", error); }
    }

    private static string Normalize(string snapshot, (double X, double Y)? placement = null)
    {
        if (snapshot.Contains('\0') || Utf8.GetByteCount(snapshot) > MaxBytes)
            throw new IOException("Invalid or oversized prefab fragment.");
        try
        {
            if (JsonNode.Parse(snapshot) is not JsonObject document ||
                document["format"] is not JsonValue format || !format.TryGetValue<string>(out var kind) || kind != "pixie-entities" ||
                document["version"] is not JsonValue schema || !schema.TryGetValue<int>(out var version) || version is < 1 or > 3 ||
                document["entities"] is not JsonArray { Count: > 0 } entities || entities.Any(entity => entity is not JsonObject))
                throw new IOException("A prefab must contain a supported entity fragment with at least one entity.");

            if (version == 2)
            {
                document["sceneScopes"] = new JsonArray();
                foreach (var entity in entities.OfType<JsonObject>()) entity.Remove("sceneScope");
            }
            if (version == 3)
            {
                var ids = entities.OfType<JsonObject>().Select(entity => entity["id"]?.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var entity in entities.OfType<JsonObject>())
                    if (entity["parent2D"] is { } parent && !ids.Contains(parent.GetValue<string>()))
                        throw new IOException("Select the prefab's parent entities along with their children.");
            }
            if (placement is { } point) PlaceRoots(entities, version, point);
            var text = document.ToJsonString() + "\n";
            if (Utf8.GetByteCount(text) > MaxBytes)
                throw new IOException("The prefab exceeds the scene fragment size limit.");
            return text;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new IOException("The prefab fragment is invalid.", error);
        }
    }

    private static void PlaceRoots(JsonArray entities, int version, (double X, double Y) point)
    {
        var roots = new List<(JsonObject Transform, double X, double Y)>();
        foreach (var entity in entities.OfType<JsonObject>())
        {
            if (version == 3 && entity["parent2D"] != null) continue;
            if (entity["components"] is not JsonObject components ||
                components["Transform2D"] is not JsonObject transform) continue;

            if (transform["position"] is not { } position)
            {
                roots.Add((transform, 0, 0));
                continue;
            }
            if (position is not JsonArray { Count: 2 } coordinates ||
                coordinates[0] is not JsonValue x || !x.TryGetValue<double>(out var worldX) ||
                coordinates[1] is not JsonValue y || !y.TryGetValue<double>(out var worldY) ||
                !double.IsFinite(worldX) || !double.IsFinite(worldY))
                throw new IOException("The prefab contains an invalid root position.");
            roots.Add((transform, worldX, worldY));
        }
        if (roots.Count == 0) throw new IOException("The prefab needs a root Transform2D for viewport placement.");

        var (_, anchorX, anchorY) = roots[0];
        foreach (var (transform, worldX, worldY) in roots)
        {
            var x = point.X + (worldX - anchorX);
            var y = point.Y + (worldY - anchorY);
            if (!double.IsFinite(x) || !double.IsFinite(y))
                throw new IOException("The prefab placement is outside the supported coordinate range.");
            transform["position"] = new JsonArray(x, y);
        }
    }
}
