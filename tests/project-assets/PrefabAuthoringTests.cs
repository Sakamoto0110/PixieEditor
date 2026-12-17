using System.Text.Json;
using System.Text.Json.Nodes;
using Hexa.NET.GLFW;
using PixieEditor.Editing;
using PixieEditor.Native;
using PixieEditor.Ui;

internal static class PrefabAuthoringTests
{
    internal static unsafe int Run(string root, string catalogHash, string work, string? samples = null)
    {
        var sdk = EngineSdk.Load(root, "authoring", "Release", "prefab fixture", expectedManifestSha256: catalogHash);
        GameLibrary.SelectSdk(sdk);
        if (GLFW.Init() == 0) return 3;
        GLFW.WindowHint(GLFW.GLFW_VISIBLE, GLFW.GLFW_FALSE);
        GLFW.WindowHint(GLFW.GLFW_CONTEXT_VERSION_MAJOR, 4);
        GLFW.WindowHint(GLFW.GLFW_CONTEXT_VERSION_MINOR, 5);
        GLFW.WindowHint(GLFW.GLFW_OPENGL_PROFILE, GLFW.GLFW_OPENGL_CORE_PROFILE);
        var window = GLFW.CreateWindow(160, 100, "Prefab authoring test context", default, default);
        if (window.Handle == null)
        {
            GLFW.Terminate();
            return 4;
        }
        try
        {
            GLFW.MakeContextCurrent(window);
            GameLibrary.Use(sdk.RuntimePath);
            CheckScene(Path.Combine(work, "legacy"), 1, samples);
            CheckScene(Path.Combine(work, "scoped"), 2, samples);
            var legacy = Path.Combine(work, "legacy");
            CheckHierarchyAssets(legacy);
            Console.WriteLine("Prefab authoring passed for legacy and scoped scenes.");
            return 0;
        }
        finally
        {
            GLFW.DestroyWindow(window);
            GLFW.Terminate();
        }
    }

    private static void CheckScene(string folder, int version, string? samples)
    {
        EngineSession.CreateProject(folder);
        var projectFile = Directory.GetFiles(folder, "*.pixie").Single();
        using var project = JsonDocument.Parse(File.ReadAllText(projectFile));
        var scenePath = Path.Combine(folder, project.RootElement.GetProperty("startScene").GetString()!);
        var scene = JsonNode.Parse("""
            {"format":"pixie-scene","version":1,"seed":123,"entities":[
              {"id":"a","name":"Door","components":{"Transform2D":{"position":[44,35]},"Collider2D":{"halfSize":[12,45]}}},
              {"id":"b","name":"Pressure plate","components":{"Transform2D":{"position":[22,65]},"Collider2D":{"halfSize":[20,3],"sensor":true}}}
            ]}
            """)!.AsObject();
        scene["version"] = version;
        if (version == 2)
        {
            scene["sceneScopes"] = JsonNode.Parse("""[{"id":"7","name":"Original scope"}]""");
            foreach (var entity in scene["entities"]!.AsArray()) entity!["sceneScope"] = "7";
        }
        File.WriteAllText(scenePath, scene.ToJsonString());

        using var session = EngineSession.OpenProject(160, 100, folder);
        Require(session.SceneFormatVersion == version, "open the requested scene version");
        var selection = new Selection();
        var history = new History();
        var authoring = new Authoring(session, selection, history);
        var recorder = new EditRecorder(session, history, () => authoring.Recording);
        authoring.SceneEditor = new SceneDocumentEditor(session, selection, history, recorder, () => false, () => { });
        selection.Set([session.Find(0xa)!.Value, session.Find(0xb)!.Value]);

        const string name = "Door and pressure plate";
        const string path = "prefabs/Door and pressure plate.prefab.json";
        Require(authoring.SavePrefab(name) == path, "save the selection as a prefab");
        Require(ProjectAssets.Browse(folder).Paths.Contains(path), "list the new prefab in the catalog");
        var bytes = File.ReadAllBytes(Path.Combine(folder, path));
        Require(authoring.SavePrefab(name) == null, "refuse to replace an existing prefab of the same name");
        Require(bytes.SequenceEqual(File.ReadAllBytes(Path.Combine(folder, path))), "preserve the existing prefab bytes");
        Require(authoring.SavePrefab("../escape") == null, "reject a name outside the prefab folder");
        using var fragment = JsonDocument.Parse(ProjectPrefab.Load(folder, path));
        if (version == 2)
        {
            Require(fragment.RootElement.GetProperty("sceneScopes").GetArrayLength() == 0, "omit source scope definitions");
            Require(fragment.RootElement.GetProperty("entities").EnumerateArray().All(entity => !entity.TryGetProperty("sceneScope", out _)),
                "omit source scope membership");
        }

        Require(authoring.InstantiatePrefab(path), "instantiate the saved asset through Authoring");
        var copies = selection.Items.ToArray();
        var ids = copies.Select(entity => session.SceneId(entity)!.Value).ToArray();
        Require(ids.Length == 2 && ids.Distinct().Count() == 2 && ids.All(id => id > 0 && id != 0xa && id != 0xb), "select two new scene IDs");
        var door = copies.Single(entity => session.EntityName(entity) == "Door");
        var plate = copies.Single(entity => session.EntityName(entity) == "Pressure plate");
        var transform = session.TypeIndex("Transform2D");
        var collider = session.TypeIndex("Collider2D");
        var sensor = session.FieldIndex(collider, "sensor");
        Require(session.Get(door, transform, session.FieldIndex(transform, "position")).X == 44, "preserve the door's position");
        Require(session.Get(plate, collider, sensor).X == 1, "preserve the pressure plate's sensor");
        authoring.Undo();
        Require(ids.All(id => session.Find(id) == null) && session.Find(0xa) != null && session.Find(0xb) != null, "undo only the instance");
        authoring.Redo();
        Require(ids.All(id => session.Find(id) != null), "restore the same instance IDs on redo");

        var at = session.ViewToWorld(130, 75);
        Require(authoring.InstantiatePrefab(path, at), "place a prefab group at the viewport pointer");
        var placed = selection.Items.ToArray();
        var placedDoor = placed.Single(entity => session.EntityName(entity) == "Door");
        var placedPlate = placed.Single(entity => session.EntityName(entity) == "Pressure plate");
        var position = session.FieldIndex(transform, "position");
        var doorAt = session.Get(placedDoor, transform, position);
        var plateAt = session.Get(placedPlate, transform, position);
        Require(doorAt.X == at.X && doorAt.Y == at.Y, "put the first root under the pointer");
        Require(plateAt.X == at.X - 22 && plateAt.Y == at.Y + 30, "preserve the spacing of the roots");
        Require(bytes.SequenceEqual(File.ReadAllBytes(Path.Combine(folder, path))), "keep the original prefab file for later drops");
        var placedIds = placed.Select(entity => session.SceneId(entity)!.Value).ToArray();
        var placedDoorId = session.SceneId(placedDoor)!.Value;
        authoring.Undo();
        Require(placedIds.All(id => session.Find(id) == null) && ids.All(id => session.Find(id) != null), "undo just the placed prefab");
        authoring.Redo();
        var restoredDoor = session.Get(session.Find(placedDoorId)!.Value, transform, position);
        Require(restoredDoor.X == at.X && restoredDoor.Y == at.Y, "restore the placement on redo");

        if (samples != null)
        {
            foreach (var (file, assetName, sensorValue) in new[]
                     { ("door.prefab.json", "Door prefab", 0), ("pressure-plate.prefab.json", "Pressure plate prefab", 1) })
            {
                var relative = $"prefabs/{file}";
                File.Copy(Path.Combine(samples, file), Path.Combine(folder, relative));
                Require(authoring.InstantiatePrefab(relative, at), $"place the shipped {assetName} example");
                var entity = selection.Items.Single();
                var located = session.Get(entity, transform, position);
                Require(session.EntityName(entity) == assetName && session.Has(entity, session.TypeIndex("Shape")) &&
                        located.X == at.X && located.Y == at.Y && session.Get(entity, collider, sensor).X == sensorValue,
                    $"preserve the geometry and collider of the shipped {assetName} example");
            }
        }

        var beforeInvalid = session.Entities().Length;
        const string invalid = "prefabs/Invalid.prefab.json";
        File.WriteAllText(Path.Combine(folder, invalid), "{\"format\":\"pixie-entities\",\"version\":2,\"entities\":[]}");
        Require(!authoring.InstantiatePrefab(invalid) && session.Entities().Length == beforeInvalid,
            "reject an invalid prefab without editing the scene");
    }

    private static void CheckHierarchyAssets(string folder)
    {
        const string hierarchy = """
            {"format":"pixie-entities","version":3,"entities":[
              {"id":"a","components":{"Transform2D":{"position":[10,21]}}},
              {"id":"b","parent2D":"a","components":{"Transform2D":{"position":[4,6]}}}]}
            """;
        var path = ProjectPrefab.Save(folder, "Hierarchy", hierarchy);
        using var asset = JsonDocument.Parse(ProjectPrefab.Load(folder, path, (100, 200)));
        Require(asset.RootElement.GetProperty("entities")[1].GetProperty("parent2D").GetString() == "a", "preserve internal parent links");
        var rootPosition = asset.RootElement.GetProperty("entities")[0].GetProperty("components").GetProperty("Transform2D").GetProperty("position");
        var childPosition = asset.RootElement.GetProperty("entities")[1].GetProperty("components").GetProperty("Transform2D").GetProperty("position");
        Require(rootPosition[0].GetDouble() == 100 && rootPosition[1].GetDouble() == 200, "move the hierarchy root");
        Require(childPosition[0].GetDouble() == 4 && childPosition[1].GetDouble() == 6, "preserve the child's local position");
        try
        {
            ProjectPrefab.Save(folder, "External parent", hierarchy.Replace("\"parent2D\":\"a\"", "\"parent2D\":\"f\"", StringComparison.Ordinal));
            throw new InvalidOperationException("An external parent was accepted.");
        }
        catch (IOException) { }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Prefab fixture failed to {message}.");
    }
}
