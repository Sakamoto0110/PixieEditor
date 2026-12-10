using System.Diagnostics;
using System.Text.Json.Nodes;
using Hexa.NET.GLFW;
using PixieEditor.Editing;
using PixieEditor.Native;
using PixieEditor.Ui;

if (args.Length != 4 || args[0] is not ("independent" or "legacy" or "reject-sdk")) return 2;
return Run(args[0], Path.GetFullPath(args[1]), args[2], Path.GetFullPath(args[3]));

static unsafe int Run(string mode, string sdkPath, string manifestHash, string work)
{
    if (mode == "reject-sdk")
    {
        var refused = false;
        try { _ = EngineSdk.Load(sdkPath, expectedManifestSha256: manifestHash); }
        catch (EngineException error) when (error.Message.Contains("does not support the selected native API", StringComparison.Ordinal))
        { refused = true; }
        Check(refused, "incompatible native C API revision is refused");
        return 0;
    }
    var sdk = EngineSdk.Load(sdkPath, expectedManifestSha256: manifestHash);
    GameLibrary.SelectSdk(sdk);
    if (GLFW.Init() == 0) return 3;
    GLFW.WindowHint(GLFW.GLFW_VISIBLE, GLFW.GLFW_FALSE);
    GLFW.WindowHint(GLFW.GLFW_CONTEXT_VERSION_MAJOR, 4);
    GLFW.WindowHint(GLFW.GLFW_CONTEXT_VERSION_MINOR, 5);
    GLFW.WindowHint(GLFW.GLFW_OPENGL_PROFILE, GLFW.GLFW_OPENGL_CORE_PROFILE);
    var window = GLFW.CreateWindow(960, 600, "Independent Scenes qualification", default, default);
    if (window.Handle == null) { GLFW.Terminate(); return 4; }
    try
    {
        GLFW.MakeContextCurrent(window);
        Gl.Load();
        GameLibrary.Use(sdk.RuntimePath);
        using var process = Process.GetCurrentProcess();
        var provider = process.Modules.Cast<ProcessModule>().Single(module =>
            string.Equals(module.FileName, sdk.RuntimePath, StringComparison.OrdinalIgnoreCase));
        var actual = EngineSdk.HashFile(provider.FileName);
        Check(actual == sdk.RuntimeSha256, "loaded native provider matches the SDK profile");
        Console.WriteLine($"Runtime {provider.FileName} SHA-256 {actual} SDK {sdk.Id} build {sdk.BuildId} catalog {sdk.ManifestSha256}");
        Directory.CreateDirectory(work);
        if (mode == "independent") Independent(work, sdk);
        else Legacy(work);
        return 0;
    }
    finally
    {
        GLFW.DestroyWindow(window);
        GLFW.Terminate();
    }
}

static void Independent(string work, EngineSdk sdk)
{
    var folder = Path.Combine(work, "Independent");
    EngineSession.CreateProject(folder);
    using var session = EngineSession.OpenProject(320, 240, folder);
    var rootCatalog = Directory.GetFiles(folder, "*.pixie").Single();
    var originalWorld = session.ProjectSnapshot();
    var selection = new Selection();
    var history = new History();
    var authoring = new Authoring(session, selection, history);
    var recorder = new EditRecorder(session, history, () => authoring.Recording);
    var editor = new SceneDocumentEditor(session, selection, history, recorder, () => false, () => { });
    var viewport = new ViewportPanel(session, selection, authoring, new AssetChooser(folder)).Started();
    viewport.Mode = ViewportMode.Select;
    var scenes = new SceneAuthoring(session, selection, history, editor) { DestinationChanged = viewport.OnDestinationChanged };
    authoring.Scenes = scenes;
    var panel = new EntitiesPanel(session, selection, authoring);

    var worldEntity = authoring.CreateEntity()!.Value;
    var worldEntityId = session.SceneId(worldEntity)!.Value;
    session.Save();
    var worldHistory = history.UndoCount;
    scenes.Queue("create-destination", name: "Duplicate");
    scenes.ProcessPending();
    var first = session.ActiveDestinationId;
    Check(first != 0 && session.Destinations().Length == 2 && !session.Unsaved &&
        session.SceneFormatVersion == 2 && panel.ListedEntities(out _).Length == 0 && history.UndoCount == 0,
        "queued creation opens the isolated empty Scene and creates its own history");
    var firstEntity = authoring.CreateEntity()!.Value;
    var firstEntityId = session.SceneId(firstEntity)!.Value;
    authoring.Rename(firstEntity, "First");
    session.Save();
    var firstUndo = history.UndoCount;
    var legacyScope = scenes.Create("Legacy scope inside A");
    session.Save();
    Check(session.DestinationCount == 2 && session.SceneScopes().Single().Id == legacyScope,
        "a legacy scope inside an independent payload does not create a destination");
    scenes.Queue("create-destination", name: "Duplicate");
    scenes.ProcessPending();
    var second = session.ActiveDestinationId;
    Check(first != second && second != 0 && session.Destinations().Count(entry => entry.Name == "Duplicate") == 2,
        "duplicate destination display names retain distinct identities");
    var secondEntity = authoring.CreateEntity()!.Value;
    authoring.Rename(secondEntity, "Second");
    session.Save();
    Check(session.Render() != 0 && panel.ListedEntities(out _).Single() == secondEntity && session.Find(firstEntityId) == null,
        "only the active destination is listed and rendered");
    var point = session.WorldToView(0, 0);
    Check(session.Pick(point.X, point.Y, 3) == secondEntity, "picking resolves only the active destination at the shared coordinate");
    session.FreeCamera = (10, 12, 1.75);
    scenes.SelectDestination(first, save: false);
    Check(history.UndoCount == firstUndo + 1 && selection.Items.Count == 0 && session.SceneScopes().Single().Id == legacyScope,
        "editing reactivates the destination's own legacy scope and Undo stack");
    var selected = session.Find(firstEntityId)!.Value;
    selection.Set(selected);
    authoring.Rename(selected, "Unsaved");
    session.FreeCamera = (111, 222, 2.5);
    session.SelectViewportEnvironment(PixieEnvironmentSelectionKind.Scene, legacyScope);
    var beforeView = session.CaptureViewport();
    var beforeSelection = panel.ListedEntities(out _);
    var beforeToken = session.ProjectRevision();
    var beforeSnapshot = session.ProjectSnapshot();
    var beforeUndo = history.UndoCount;
    var catalogBeforePlay = File.ReadAllBytes(rootCatalog);
    var payloadBeforePlay = Directory.GetFiles(folder, "*.scene", SearchOption.AllDirectories)
        .ToDictionary(path => path, EngineSdk.HashFile);
    Refuses(() => scenes.SelectDestination(second, save: false), "switching a dirty destination requires confirmation and Save");
    Check(session.ActiveDestinationId == first && session.Unsaved && session.CaptureViewport() == beforeView &&
        selection.Items.SequenceEqual([selected]) && session.ProjectRevision().Equals(beforeToken),
        "refused edit switch keeps the selection, view, dirty payload and generation");

    viewport.StartPlaying();
    Check(!session.Editing && session.ActiveDestinationId == 0 && selection.Items.Count == 0 &&
        session.Find(worldEntityId) != null && session.Find(firstEntityId) == null && viewport.Mode == ViewportMode.Game,
        "Play opens the saved World and discards authoring handles");
    Refuses(session.Save, "Play cannot write a destination's authoring file");
    selection.Set(session.Find(worldEntityId)!.Value);
    session.FreeCamera = (5, 6, 1.5);
    viewport.StopPlaying();
    Check(session.Editing && session.ActiveDestinationId == first && session.Unsaved &&
        session.ProjectSnapshot() == beforeSnapshot && session.CaptureViewport() == beforeView &&
        history.UndoCount == beforeUndo && viewport.Mode == ViewportMode.Select &&
        selection.Items.SequenceEqual([session.Find(firstEntityId)!.Value]) && selection.Anchor == selection.Items[0] &&
        panel.ListedEntities(out _).Length == beforeSelection.Length &&
        File.ReadAllBytes(rootCatalog).SequenceEqual(catalogBeforePlay) &&
        payloadBeforePlay.All(pair => EngineSdk.HashFile(pair.Key) == pair.Value),
        "Stop restores the original dirty destination, authored selection, view and history without changing files");

    var handoff = CodeReopen.Capture(session, selection.Items, null, selection.Anchor);
    using (var reopened = EngineSession.OpenProject(320, 240, folder))
    {
        var restored = CodeReopen.Restore(reopened, handoff);
        Check(restored.Version == 3 && restored.Destination == first && reopened.ActiveDestinationId == first &&
            reopened.Unsaved && reopened.ProjectSnapshot() == beforeSnapshot && reopened.CaptureViewport() == beforeView &&
            reopened.Find(firstEntityId) != null && reopened.Find(worldEntityId) == null,
            "code reopen selects the independent destination before restoring its unsaved snapshot");
    }
    scenes.Queue("rename-destination", first, "Renamed");
    scenes.ProcessPending();
    Check(session.Destinations().Single(entry => entry.Id == first).Name == "Renamed" &&
        session.ActiveDestinationId == first && session.Unsaved, "rename retains the stable destination ID and unsaved authorship");
    scenes.SelectDestination(second, save: true);
    Check(session.ActiveDestinationId == second && session.FreeCamera == (10, 12, 1.75) &&
        !session.Unsaved && history.UndoCount == 2, "confirmed Save and switch restores the other destination's view and Undo stack");
    scenes.SelectDestination(0, save: false);
    Check(session.Find(worldEntityId) != null && session.ProjectSnapshot() != originalWorld &&
        history.UndoCount == worldHistory, "returning to World restores only World authorship and history");
    scenes.SelectDestination(first, save: false);
    Check(session.EntityName(session.Find(firstEntityId)!.Value) == "Unsaved" && !session.Unsaved,
        "confirmed switching saved only the original dirty destination");
    using var final = EngineSession.OpenProject(320, 240, folder);
    Check(final.ActiveDestinationId == 0 && final.Destinations().Single(entry => entry.Id == first).Name == "Renamed",
        "the saved catalog reopens at World with stable Scene identity");

    var invalid = session.CreateDestination("Invalid fixture");
    var invalidFile = JsonNode.Parse(File.ReadAllText(rootCatalog))!["independentScenes"]!.AsArray()
        .Single(entry => entry!["id"]!.GetValue<string>() == $"{invalid:x16}")!["path"]!.GetValue<string>();
    File.WriteAllText(Path.Combine(folder, invalidFile), "{malformed payload");
    var invalidBefore = session.ProjectRevision();
    Refuses(() => scenes.SelectDestination(invalid, save: false), "an invalid Edit destination is refused");
    Check(session.ActiveDestinationId == first && session.ProjectRevision().Equals(invalidBefore), "invalid Edit switch preserves the active generation");
    var module = ModuleRoute.Build(sdk, folder, work, first, second, invalid);
    var editedEntity = session.Find(firstEntityId)!.Value;
    selection.Set(editedEntity);
    authoring.Rename(editedEntity, "Unsaved across game transitions");
    var authored = session.ProjectSnapshot();
    var editView = session.CaptureViewport();
    using (var candidate = session.OpenReloadCandidate(320, 240, module))
    {
        Check(candidate.ActiveDestinationId == first && candidate.Unsaved && candidate.ProjectSnapshot() == authored &&
            candidate.CaptureViewport() == editView, "in-place code reload selects the destination before restoring authoring");
        selection.PreserveThrough(session, () => session.PublishReload(candidate, module));
    }
    viewport.StartPlaying();
    session.Paused = true;
    Check(session.ActiveDestinationId == 0, "module Play starts from saved World");
    var generation = session.BindingRevision;
    viewport.AdvancePlayback();
    Check(session.ActiveDestinationId == first && session.BindingRevision > generation &&
        session.EntityName(session.Find(firstEntityId)!.Value) == "Unsaved" && session.Stats.Elapsed == 0,
        "viewport Step publishes A from its saved state and refreshes the generation");

    selection.Set(session.Find(firstEntityId)!.Value);
    generation = session.BindingRevision;
    foreach (var target in new[] { ulong.MaxValue, invalid })
    {
        viewport.AdvancePlayback();
        var refusal = session.DestinationRefusal();
        Check(refusal is { } details && details.Id == target && details.Message.Length > 0 &&
            session.ActiveDestinationId == first && !session.Editing && session.BindingRevision == generation &&
            selection.Items.SequenceEqual([session.Find(firstEntityId)!.Value]),
            $"refusal for {target:x16} leaves the live selection and generation intact");
    }
    viewport.AdvancePlayback();
    Check(session.ActiveDestinationId == second && session.BindingRevision > generation && selection.Items.Count == 0 &&
        panel.ListedEntities(out _).Length == 1, "successful transition to B discards stale selection and lists B");
    viewport.AdvancePlayback();
    Check(session.ActiveDestinationId == first && session.Stats.Elapsed == 0, "returning to A reconstructs its saved clock");
    viewport.AdvancePlayback();
    Check(session.ActiveDestinationId == 0 && session.Find(worldEntityId) != null, "game callbacks return to World");
    selection.Set(session.Find(worldEntityId)!.Value);
    generation = session.BindingRevision;
    var nativeGeneration = session.ProjectRevision().WorldRevision;
    session.Paused = false;
    viewport.AdvancePlayback(0.05);
    Check(session.ActiveDestinationId == 0 && session.ProjectRevision().WorldRevision >= nativeGeneration + 2 &&
        session.BindingRevision > generation && selection.Items.Count == 0,
        "Advance invalidates selection even when two transitions return to the same destination");
    viewport.StopPlaying();
    Check(session.ActiveDestinationId == first && session.Unsaved && session.ProjectSnapshot() == authored &&
        session.CaptureViewport() == editView && selection.Items.SequenceEqual([session.Find(firstEntityId)!.Value]),
        "Stop restores dirty A and its view after the complete game route");
}

static void Legacy(string work)
{
    var folder = Path.Combine(work, "Legacy");
    EngineSession.CreateProject(folder);
    var catalog = Directory.GetFiles(folder, "*.pixie").Single();
    var originalCatalog = File.ReadAllBytes(catalog);
    var path = Directory.GetFiles(Path.Combine(folder, "scenes"), "*.scene").Single();
    var originalScene = File.ReadAllBytes(path);
    using (var session = EngineSession.OpenProject(320, 240, folder))
    {
        Check(session.SceneFormatVersion == 1 && session.ActiveDestinationId == 0 &&
            session.DestinationCount == 1 && File.ReadAllBytes(path).SequenceEqual(originalScene), "v1 opens unchanged in World");
        var selection = new Selection();
        var history = new History();
        var authoring = new Authoring(session, selection, history);
        var recorder = new EditRecorder(session, history, () => authoring.Recording);
        var editor = new SceneDocumentEditor(session, selection, history, recorder, () => false, () => { });
        var scenes = new SceneAuthoring(session, selection, history, editor);
        scenes.Convert();
        var first = session.Entities()[0];
        var firstId = session.SceneId(first)!.Value;
        _ = authoring.CreateEntity() ?? throw new InvalidOperationException("Could not create an unscoped fixture entity.");
        var scope = scenes.Create("Legacy scope");
        scenes.Transfer([firstId], scope);
        scenes.Select(scope);
        var panel = new EntitiesPanel(session, selection, authoring);
        Check(panel.ListedEntities(out _).Length == 1 && session.Entities().Length > 1 && session.DestinationCount == 1,
            "v2 membership filters the list and shares the World");
        selection.PreserveThrough(session, session.Play);
        selection.PreserveThrough(session, session.Stop);
        Check(selection.Scope == scope && session.Unsaved, "legacy Play and Stop preserve scoped unsaved authorship");
    }
    var v3 = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(originalScene))!;
    v3["version"] = 3;
    File.WriteAllText(path, v3.ToJsonString());
    using (var session = EngineSession.OpenProject(320, 240, folder))
        Check(session.SceneFormatVersion == 3 && session.HasParenting && session.DestinationCount == 1, "v3 parenting remains in World");
    Check(File.ReadAllBytes(catalog).SequenceEqual(originalCatalog), "legacy regression never opts in at the project catalog");
}

static void Check(bool passed, string description)
{
    if (!passed) throw new InvalidOperationException(description);
    Console.WriteLine($"PASS {description}");
}

static void Refuses(Action action, string description)
{
    var failed = false;
    try { action(); }
    catch (EngineException) { failed = true; }
    Check(failed, description);
}
