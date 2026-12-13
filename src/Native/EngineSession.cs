using System.Text;

namespace PixieEditor.Native;

/// <summary>Reports an Editor or native Engine operation failure.</summary>
/// <remarks>When supplied, the result and last error text preserve the native failure details.</remarks>
public sealed class EngineException(string message, PixieResult? result = null, string? nativeError = null) : Exception(message)
{
    public PixieResult? Result { get; } = result;
    public string? NativeError { get; } = nativeError;
}

/// <summary>Owns the native PixieSession and exposes its current World through the C API.</summary>
/// <remarks>
/// Call on the session owner thread with its GL context current. Native call failures surface as
/// <see cref="EngineException"/>. A World replacement invalidates entity handles and Inspector
/// bindings. Resolve authored entities again by scene ID, and dispose before tearing down the context.
/// </remarks>
public sealed unsafe partial class EngineSession : IDisposable
{
    private nint Handle;
    internal Editing.SessionEditGate Edits { get; } = new();
    private byte[]? SnapshotBuffer;
    private byte[]? FragmentBuffer;
    internal Func<string, ulong[], bool, uint[]>? RestoreFragmentCandidate { get; set; }
    internal Func<string, ulong[], uint[]>? RestoreHistoryFragmentCandidate { get; set; }
    internal Func<string, uint[]>? RestoreHistoryDocumentCandidate { get; set; }
    private readonly int OwnerThread = Environment.CurrentManagedThreadId;
    internal int LastSnapshotNativeCalls { get; private set; }
    internal int SnapshotBufferCapacity => SnapshotBuffer?.Length ?? 0;
    private Dictionary<string, int> TypeIndices = [];
    private Dictionary<(int Type, string Field), int> FieldIndices = [];
    /// <summary>Session-local stamp for discarding bindings after invalidation.</summary>
    internal long BindingRevision { get; private set; }
    internal event Action? BindingsReplacing;
    /// <summary>Lets subscribers finish edits against the current World before replacement.</summary>
    internal void PrepareBindingsReplacement()
    {
        Edits.RequireMutation();
        BindingsReplacing?.Invoke();
    }
#if PIXIE_DEVELOPMENT
    private byte[]? DevelopmentResponse;
    internal long DevelopmentGeneration => BindingRevision;
    internal void InvalidateDevelopmentBindings() => ++BindingRevision;
    internal string DispatchDevelopment(string request)
    {
        if (Encoding.UTF8.GetByteCount(request) > 65536 || request.Contains('\0'))
            throw new ArgumentException("Invalid or oversized development request.");
        if (Edits.IsBlocked)
        {
            var input = System.Text.Json.Nodes.JsonNode.Parse(request)!.AsObject();
            if (!global::PixieEditor.Editing.SessionEditGate.IsReadOnlyWorldCommand(input["method"]?.GetValue<string>() ?? "", input["params"] as System.Text.Json.Nodes.JsonObject))
                Edits.RequireMutation();
        }
        DevelopmentResponse ??= new byte[4 * 1024 * 1024];
        fixed (byte* response = DevelopmentResponse)
            Check(PixieCapi.DevDispatch(Handle, request, response, DevelopmentResponse.Length), "dispatch development command");
        var length = Array.IndexOf(DevelopmentResponse, (byte)0);
        if (length < 0) throw new EngineException("Development response lacks its terminator.");
        return new UTF8Encoding(false, true).GetString(DevelopmentResponse, 0, length);
    }
#endif

    private EngineSession(nint handle)
    {
        Handle = handle;
        for (var t = 0; t < TypeCount; t++)
            TypeIndices[TypeName(t)] = t;
    }

    public static EngineSession Create(int width, int height, ulong seed)
    {
        CheckVersion();
        Check(PixieCapi.SessionCreate(width, height, seed, out var handle), "create the session");
        return new EngineSession(handle);
    }

    // A session for the project in `folder`, which starts in edit mode.
    public static EngineSession OpenProject(int width, int height, string folder)
    {
        CheckVersion();
        Check(PixieCapi.SessionOpenProject(width, height, folder, out var handle), "open the project");
        return new EngineSession(handle) { ProjectFolder = folder };
    }

    internal EngineSession OpenReloadCandidate(int width, int height, string module)
    {
        var open = GameLibrary.OpenProjectModule ?? throw new EngineException("The selected SDK does not support reloading project code.");
        var folder = ProjectFolder ?? throw new EngineException("Open a project before reloading code.");
        Check(open(width, height, folder, module, out var handle), "open the rebuilt project module");
        EngineSession? candidate = null;
        try
        {
            candidate = new EngineSession(handle) { ProjectFolder = folder };
            candidate.SelectDestination(ActiveDestinationId);
            if (Unsaved) candidate.ProjectRestore(ProjectSnapshot());
            candidate.RestoreViewport(CaptureViewport());
            candidate.PhysicsDebug = PhysicsDebug;
            candidate.LightingDebug = LightingDebug;
            candidate.TimeScale = TimeScale;
            candidate.Cursor(-1, -1);
            return candidate;
        }
        catch
        {
            if (candidate != null) candidate.Dispose();
            else PixieCapi.SessionDestroy(handle);
            throw;
        }
    }

    internal void PublishReload(EngineSession candidate, string module)
    {
        GameLibrary.PublishProjectModule(module);
        (Handle, candidate.Handle) = (candidate.Handle, Handle);
        TypeIndices = candidate.TypeIndices;
        FieldIndices = candidate.FieldIndices;
        ++BindingRevision;
    }

    // Makes a new project in `folder`, which must be empty or not exist yet; needs no session.
    public static void CreateProject(string folder)
    {
        CheckVersion();
        Check(PixieCapi.ProjectCreate(folder), "create the project");
    }

    private static void CheckVersion()
    {
        if (PixieCapi.ApiVersion() != PixieCapi.Version)
            throw new EngineException($"The game's library has C API version {PixieCapi.ApiVersion()}; the editor needs {PixieCapi.Version}.");
    }

    // The folder of the open project, or null for a game opened without one.
    public string? ProjectFolder { get; private init; }

    public PixieMode Mode => (PixieMode)PixieCapi.SessionMode(Handle);
    public bool Editing => Mode == PixieMode.Edit;
    public bool Unsaved => PixieCapi.ProjectUnsaved(Handle) != 0;
    public uint PhysicsDebug
    {
        get { Check(PixieCapi.PhysicsDebugGet(Handle, out var flags), "read physics debug options"); return flags; }
        set { Edits.RequireMutation(); Check(PixieCapi.PhysicsDebugSet(Handle, value), "set physics debug options"); }
    }

    public uint LightingDebug
    {
        get { Check(PixieCapi.LightingDebugGet(Handle, out var flags), "read lighting debug options"); return flags; }
        set { Edits.RequireMutation(); Check(PixieCapi.LightingDebugSet(Handle, value), "set lighting debug options"); }
    }

    public (PixieEnvironmentSelectionKind Kind, ulong SceneId) ViewportEnvironmentSelection
    {
        get
        {
            Check(PixieCapi.ViewportEnvironmentGet(Handle, out var kind, out var sceneId), "read the viewport Environment selection");
            return (kind, sceneId);
        }
    }

    public void SelectViewportEnvironment(PixieEnvironmentSelectionKind kind, ulong sceneId = 0) =>
        Check(PixieCapi.ViewportEnvironmentSet(Handle, kind, sceneId), "select the viewport Environment");

    public PixieViewportEnvironment ViewportEnvironment
    {
        get
        {
            Check(PixieCapi.ViewportEnvironmentResolve(Handle, out var resolution, out var lighting, null, 0, out var length),
                "measure the viewport Environment diagnostic");
            if (length < 0 || length > 1024 * 1024) throw new EngineException("The viewport Environment diagnostic exceeds 1 MiB.");
            var buffer = new byte[length + 1];
            fixed (byte* text = buffer)
                Check(PixieCapi.ViewportEnvironmentResolve(Handle, out resolution, out lighting, text, buffer.Length, out length),
                    "resolve the viewport Environment");
            return new(resolution, lighting, new UTF8Encoding(false, true).GetString(buffer, 0, length));
        }
    }

    internal System.Text.Json.Nodes.JsonObject PresentationSnapshot()
    {
        Check(PixieCapi.PresentationSnapshot(Handle, null, 0, out var length), "measure presentation");
        if (length < 0 || length > 16 * 1024 * 1024) throw new EngineException("Presentation catalog exceeds16MiB.");
        var bytes = new byte[length + 1];
        fixed (byte* text = bytes) Check(PixieCapi.PresentationSnapshot(Handle, text, bytes.Length, out length), "read presentation");
        return System.Text.Json.Nodes.JsonNode.Parse(Encoding.UTF8.GetString(bytes, 0, length))!.AsObject();
    }
    internal (int Kind, ulong Entity, ulong Scene) ViewportCameraSelection
    {
        get { Check(PixieCapi.ViewportCameraGet(Handle, out var kind, out var entity, out var scene), "read camera choice"); return (kind, entity, scene); }
    }
    internal void SelectViewportCamera(int kind, ulong entity = 0, ulong scene = 0) =>
        Check(PixieCapi.ViewportCameraSet(Handle, kind, entity, scene), "select camera");
    internal (double X, double Y, double Zoom) FreeCamera
    {
        get { Check(PixieCapi.FreeCameraGet(Handle, out var x, out var y, out var zoom), "read free camera"); return (x, y, zoom); }
        set { Check(PixieCapi.FreeCameraSet(Handle, value.X, value.Y, value.Zoom), "restore free camera"); }
    }
    internal sealed record ViewportState((PixieEnvironmentSelectionKind Kind, ulong SceneId) Environment,
        (int Kind, ulong Entity, ulong Scene) Camera, (double X, double Y, double Zoom) FreeCamera);

    internal ViewportState CaptureViewport() => new(ViewportEnvironmentSelection, ViewportCameraSelection, FreeCamera);

    internal void RestoreViewport(ViewportState state)
    {
        SelectViewportEnvironment(state.Environment.Kind, state.Environment.SceneId);
        SelectViewportCamera(state.Camera.Kind, state.Camera.Entity, state.Camera.Scene);
        FreeCamera = state.FreeCamera;
    }

    internal string CameraDiagnostic
    {
        get {
            Check(PixieCapi.ViewportCameraResolve(Handle, out _, out _, out _, out _, null, 0, out var length), "measure camera diagnostic");
            if (length < 0 || length > 1024 * 1024) throw new EngineException("Camera diagnostic exceeds1MiB.");
            var bytes = new byte[length + 1];
            fixed (byte* text = bytes) Check(PixieCapi.ViewportCameraResolve(Handle, out _, out _, out _, out _, text, bytes.Length, out length), "resolve camera");
            return Encoding.UTF8.GetString(bytes, 0, length);
        }
    }

    public PixieSceneScope[] SceneScopes()
    {
        Check(PixieCapi.SceneScopeCount(Handle, out var count), "count Scene scopes");
        if (count < 0 || count > 1_000_000) throw new EngineException("The Scene scope catalog is too large.");
        var scopes = new PixieSceneScope[count];
        for (var index = 0; index < count; ++index)
        {
            Check(PixieCapi.SceneScopeAt(Handle, index, out var id, null, 0, out var length), "measure a Scene scope name");
            if (length < 0 || length > 1024 * 1024) throw new EngineException("A Scene scope name exceeds 1 MiB.");
            var buffer = new byte[length + 1];
            fixed (byte* text = buffer)
                Check(PixieCapi.SceneScopeAt(Handle, index, out id, text, buffer.Length, out length), "read a Scene scope");
            scopes[index] = new(id, new UTF8Encoding(false, true).GetString(buffer, 0, length));
        }
        return scopes;
    }

    public PixieColliderHandles2D? ColliderHandles2D(uint entity, int shape) =>
        Found(PixieCapi.ColliderHandles2D(Handle, entity, shape, out var handles), "read collider handles") ? handles : null;

    public void DragCollider2D(uint entity, int shape, int kind, double x, double y, bool snap) {
        Edits.RequireMutation();
        Check(PixieCapi.ColliderDrag2D(Handle, entity, shape, kind, x, y, snap ? 1 : 0), "drag collider geometry");
    }

    // Native effective properties, never saved or computed again by the editor.
    public PixieBodyMass2D? BodyMass2D(uint entity) =>
        Found(PixieCapi.BodyMass2D(Handle, entity, out var mass), "read body mass") ? mass : null;

    /// <summary>Enters Play mode through the native project session and invalidates bindings.</summary>
    public void Play()
    {
        Edits.RequireMutation();
        PrepareBindingsReplacement();
        Check(PixieCapi.SessionPlay(Handle), "play");
        ++BindingRevision;
    }
    /// <summary>Restores the authored edit World and invalidates Play bindings.</summary>
    public void Stop()
    {
        Edits.RequireMutation();
        PrepareBindingsReplacement();
        Check(PixieCapi.SessionStop(Handle), "stop");
        ++BindingRevision;
    }
    public void Save() {
        Edits.RequireMutation();
        Check(PixieCapi.ProjectSave(Handle), "save the scene");
    }

    // The complete authored scene, including World defaults and empty scopes.
    public string ProjectSnapshot()
    {
        if (Environment.CurrentManagedThreadId != OwnerThread) throw new EngineException("Snapshot capture requires the session owner thread.");
        const int maximum = 128 * 1024 * 1024;
        SnapshotBuffer ??= new byte[64 * 1024];
        LastSnapshotNativeCalls = 0;
        for (var attempt = 0; attempt < 2; ++attempt)
        {
            ++LastSnapshotNativeCalls;
            PixieResult result;
            int length;
            fixed (byte* text = SnapshotBuffer)
                result = PixieCapi.ProjectSnapshot(Handle, text, SnapshotBuffer.Length, out length);
            if (result is not (PixieResult.Ok or PixieResult.ErrorBuffer)) Check(result, "snapshot the authored scene");
            if (length < 0 || length > maximum) throw new EngineException("The authored scene snapshot exceeds 128 MiB.");
            if (result == PixieResult.ErrorBuffer && attempt == 0)
            {
                var needed = checked(length + 1);
                var grown = Math.Max(needed, Math.Min(maximum + 1, SnapshotBuffer.Length * 2));
                SnapshotBuffer = new byte[grown];
                continue; // Copy is not trusted; native will serialize fresh data on the retry.
            }
            Check(result, "snapshot the authored scene");
            return new UTF8Encoding(false, true).GetString(SnapshotBuffer, 0, length);
        }
        throw new EngineException("The authored scene changed during bounded snapshot capture.");
    }

    internal PixieSceneEditToken ProjectRevision()
    {
        Check(PixieCapi.ProjectRevision(Handle, out var token), "read the project revision");
        return token;
    }

    internal ulong CandidateEditRevision()
    {
        Check(PixieCapi.ProjectEditStatus(Handle, out var revision), "admit candidate editing");
        return revision;
    }

    internal int SceneFormatVersion
    {
        get { Check(PixieCapi.ProjectSceneVersion(Handle, out var version), "read scene format"); return version; }
    }
    internal ulong EntityScope(uint entity)
    {
        Check(PixieCapi.EntitySceneScope(Handle, entity, out var scope), "read entity membership"); return scope;
    }
    internal void ConvertSceneV2(PixieSceneEditToken expected)
    {
        Edits.RequirePreparation();
        Check(PixieCapi.ProjectConvertSceneV2(Handle, in expected), "convert and save scene as v2");
    }

    internal PixieSceneEditReceipt ApplySceneCandidate(string snapshot, ulong expectedRevision)
    {
        Edits.RequireMutation();
        var token = ProjectRevision(); token.WorldRevision = expectedRevision;
        return ApplySceneCandidateCore(snapshot, token);
    }

    /// <summary>Publishes with the preparation lease and blocks editing pending binding recovery.</summary>
    internal PixieSceneEditReceipt PublishSceneCandidate(string snapshot, PixieSceneEditToken expected)
    {
        Edits.RequirePreparation();
        var receipt = ApplySceneCandidateCore(snapshot, expected);
        Edits.Published(); // Trivial state write immediately after native success.
        return receipt;
    }

    internal PixieSceneEditReceipt ApplySceneCandidate(string snapshot, PixieSceneEditToken expected)
    {
        Edits.RequireMutation();
        return ApplySceneCandidateCore(snapshot, expected);
    }

    private PixieSceneEditReceipt ApplySceneCandidateCore(string snapshot, PixieSceneEditToken expected)
    {
        if (snapshot == null || snapshot.Contains('\0') || Encoding.UTF8.GetByteCount(snapshot) > 128 * 1024 * 1024)
            throw new EngineException("Candidate documents must be bounded UTF8 text without embedded NUL.");
        Check(PixieCapi.ProjectEditScene(Handle, in expected, snapshot, out var receipt), "publish scene candidate");
        ++BindingRevision;
        return receipt;
    }

    // Only the startup handoff may replace the World without a live subscriber.
    public void ProjectRestore(string snapshot)
    {
        Edits.RequireMutation();
        ArgumentNullException.ThrowIfNull(snapshot);
        if (BindingsReplacing != null)
            throw new EngineException("The authored scene can only be restored before editor bindings subscribe.");
        RestoreAuthoredDocument(snapshot);
    }

    // A parenting history step uses the same World rebuild boundary as Play and Stop.
    internal void RestoreParentingHistory(string snapshot)
    {
        if (!HasParenting || !Editing) throw new EngineException("Parenting history requires a version 3 scene in Edit mode.");
        PrepareBindingsReplacement();
        RestoreAuthoredDocument(snapshot);
    }

    private void RestoreAuthoredDocument(string snapshot)
    {
        if (Encoding.UTF8.GetByteCount(snapshot) > 128 * 1024 * 1024 || snapshot.Contains('\0'))
            throw new ArgumentException("Invalid or oversized authored scene snapshot.", nameof(snapshot));
        Check(PixieCapi.ProjectRestore(Handle, snapshot), "restore the authored scene");
        ++BindingRevision;
    }

    // A new entity of the scene, named `name`.
    public uint CreateEntity(string name)
    {
        Edits.RequireMutation();
        Check(PixieCapi.EntityCreate(Handle, name, out var entity), "create an entity");
        return entity;
    }

    public void SetName(uint entity, string name) {
        Edits.RequireMutation();
        Check(PixieCapi.EntitySetName(Handle, entity, name), "rename an entity");
    }

    // The entity's scene ID, which survives the World being built again; null for an entity that is
    // gone or not in the scene.
    public ulong? SceneId(uint entity) =>
        Found(PixieCapi.EntitySceneId(Handle, entity, out var id), "read a scene id") ? id : null;

    // The live entity with a scene ID, or null.
    public uint? Find(ulong id) => Found(PixieCapi.EntityFind(Handle, id, out var entity), "find an entity") ? entity : null;

    internal bool HasParenting => GameLibrary.SupportsParenting && ProjectFolder != null && SceneFormatVersion == 3 && AllowsWorld2D;

    internal Dictionary<uint, uint> ParentLinks(IEnumerable<uint> entities)
    {
        var links = new Dictionary<uint, uint>();
        if (!HasParenting) return links;
        foreach (var entity in entities)
        {
            Check(PixieCapi.EntityParent2D(Handle, entity, out var parent), "read the parent link");
            if (parent != uint.MaxValue) links.Add(entity, parent);
        }
        return links;
    }

    internal bool SetParents(IReadOnlyList<uint> children, uint? parent, bool keepLocal)
    {
        Edits.RequireMutation();
        if (!HasParenting) throw new EngineException("Hierarchy edits require a version 3 scene and a parenting SDK.");
        var selected = children.Distinct().ToArray();
        fixed (uint* buffer = selected)
        {
            Check(PixieCapi.EntitiesSetParent2D(Handle, buffer, selected.Length, parent ?? uint.MaxValue,
                keepLocal ? 1 : 0, out var changed), "edit the hierarchy");
            return changed != 0;
        }
    }

    // Scene entities as text, to bring them back or copy them with Restore.
    public string Snapshot(IReadOnlyList<uint> entities)
    {
        var chosen = entities.ToArray();
        fixed (uint* list = chosen)
        {
            Check(PixieCapi.EntitiesSnapshot(Handle, list, chosen.Length, null, 0, out var length), "measure a snapshot");
            var buffer = new byte[length + 1];
            fixed (byte* text = buffer)
            {
                Check(PixieCapi.EntitiesSnapshot(Handle, list, chosen.Length, text, buffer.Length, out _), "take a snapshot");
            }

            return Encoding.UTF8.GetString(buffer, 0, length);
        }
    }

    // Adds a snapshot's entities back: with their scene IDs, or as copies with new ones. Returns them.
    public void ValidateRestore(string snapshot, bool newIds, IReadOnlyList<ulong>? replacing = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var excluded = replacing?.ToArray() ?? [];
        fixed (ulong* list = excluded)
            Check(PixieCapi.EntitiesValidate(Handle, snapshot, newIds ? 1 : 0, list, excluded.Length), "validate entity restoration");
    }

    public uint[] Restore(string snapshot, bool newIds)
    {
        Edits.RequireMutation();
        if (SceneFormatVersion == 2)
            return RestoreFragmentCandidate?.Invoke(snapshot, [], newIds)
                ?? throw new EngineException("Version2 fragments require the editor candidate coordinator.");
        ValidateRestore(snapshot, newIds);
        using var document = System.Text.Json.JsonDocument.Parse(snapshot);
        var entities = new uint[document.RootElement.GetProperty("entities").GetArrayLength()];
        fixed (uint* list = entities)
        {
            PrepareBindingsReplacement();
            Check(PixieCapi.EntitiesRestore(Handle, snapshot, newIds ? 1 : 0, list, entities.Length, out var count), "restore entities");
            ++BindingRevision;
            return entities[..Math.Min(count, entities.Length)];
        }
    }

    internal string PrepareFragment(PixieSceneEditToken expected, string snapshot, bool newIds,
        ulong[] replacing, double offsetX = 0, double offsetY = 0)
    {
        Edits.RequirePreparation();
        if (snapshot.Contains('\0') || Encoding.UTF8.GetByteCount(snapshot) > 128 * 1024 * 1024)
            throw new EngineException("Invalid or oversized fragment.");
        FragmentBuffer ??= new byte[64 * 1024];
        for (var attempt = 0; attempt < 2; ++attempt)
        {
            PixieResult result; int length;
            fixed (ulong* ids = replacing)
            fixed (byte* text = FragmentBuffer)
                result = PixieCapi.ProjectPrepareFragment(Handle, in expected, snapshot, newIds ? 1 : 0,
                    ids, replacing.Length, offsetX, offsetY, text, FragmentBuffer.Length, out length);
            if (result is not (PixieResult.Ok or PixieResult.ErrorBuffer)) Check(result, "prepare fragment candidate");
            if (length < 0 || length > 128 * 1024 * 1024) throw new EngineException("Fragment proposal exceeds128 MiB.");
            if (result == PixieResult.ErrorBuffer && attempt == 0)
            {
                FragmentBuffer = new byte[checked(length + 1)];
                continue;
            }
            Check(result, "prepare fragment candidate");
            return new UTF8Encoding(false, true).GetString(FragmentBuffer, 0, length);
        }
        throw new EngineException("Fragment proposal grew during preparation.");
    }

    public (int Type, int Count) RecordInfo(uint entity, int type, int list)
    {
        Check(PixieCapi.RecordInfo(Handle, entity, type, list, out var itemType, out var count), "read record info");
        return (itemType, count);
    }
    public void EditRecord(uint entity, int type, int list, int index, bool remove)
    {
        Edits.RequireMutation();
        PrepareBindingsReplacement();
        Check(PixieCapi.RecordEdit(Handle, entity, type, list, index, remove ? 1 : 0), "edit record list");
        ++BindingRevision;
    }
    public PixieValue GetRecord(uint entity, int type, int list, int index, int field)
    {
        Check(PixieCapi.RecordGet(Handle, entity, type, list, index, field, out var value), "read record value");
        return value;
    }
    public void SetRecord(uint entity, int type, int list, int index, int field, PixieValue value) {
        Edits.RequireMutation();
        Check(PixieCapi.RecordSet(Handle, entity, type, list, index, field, in value), "write record value");
    }
    public (double X, double Y)[] GetRecordPoints(uint entity, int type, int list, int index, int field)
    {
        Check(PixieCapi.RecordGetPoints(Handle, entity, type, list, index, field, null, 0, out var count), "measure record points");
        var xy = new double[count * 2];
        fixed (double* data = xy)
            Check(PixieCapi.RecordGetPoints(Handle, entity, type, list, index, field, data, count, out _), "read record points");
        return Enumerable.Range(0, count).Select(i => (xy[2*i], xy[2*i+1])).ToArray();
    }
    public void SetRecordPoints(uint entity, int type, int list, int index, int field, IReadOnlyList<(double X, double Y)> points)
    {
        Edits.RequireMutation();
        var xy = points.SelectMany(p => new[] {p.X, p.Y}).ToArray();
        fixed (double* data = xy)
            Check(PixieCapi.RecordSetPoints(Handle, entity, type, list, index, field, data, points.Count), "write record points");
    }
    public string GetRecordText(uint entity, int type, int list, int index, int field)
    {
        Check(PixieCapi.RecordGetText(Handle, entity, type, list, index, field, null, 0, out var required), "measure record text");
        var bytes = new byte[required];
        fixed (byte* data = bytes)
            Check(PixieCapi.RecordGetText(Handle, entity, type, list, index, field, data, required, out _), "read record text");
        return Encoding.UTF8.GetString(bytes, 0, required - 1);
    }
    public void SetRecordText(uint entity, int type, int list, int index, int field, string text) {
        Edits.RequireMutation();
        Check(PixieCapi.RecordSetText(Handle, entity, type, list, index, field, text), "write record text");
    }

    public void AddComponent(uint entity, int type)
    {
        Edits.RequireMutation();
        PrepareBindingsReplacement();
        Check(PixieCapi.ComponentAdd(Handle, entity, type), $"add {TypeName(type)}");
        ++BindingRevision;
    }

    public string ComponentAdditionError(uint entity, int type)
    {
        Check(PixieCapi.ComponentAddStatus(Handle, entity, type, null, 0, out var required), "measure component admission");
        var bytes = new byte[required];
        fixed (byte* data = bytes)
            Check(PixieCapi.ComponentAddStatus(Handle, entity, type, data, bytes.Length, out _), "read component admission");
        return Encoding.UTF8.GetString(bytes, 0, bytes.Length - 1);
    }
    public void RemoveComponent(uint entity, int type)
    {
        Edits.RequireMutation();
        PrepareBindingsReplacement();
        Check(PixieCapi.ComponentRemove(Handle, entity, type), $"remove {TypeName(type)}");
        ++BindingRevision;
    }

    public void Dispose()
    {
        if (Handle == 0)
            return;

        PixieCapi.SessionDestroy(Handle);
        Handle = 0;
        SnapshotBuffer = null;
    }

    public string ProjectName => ReadString((b, n) => PixieCapi.ProjectName(Handle, b, n), "read the project name");

    public string MovementStatus
    {
        get
        {
            Check(PixieCapi.MovementStatus(Handle, null, 0, out var required), "measure movement status");
            var bytes = new byte[required];
            fixed (byte* data = bytes)
                Check(PixieCapi.MovementStatus(Handle, data, bytes.Length, out _), "read movement status");
            return Encoding.UTF8.GetString(bytes, 0, bytes.Length - 1);
        }
    }

    public PixieStats Stats
    {
        get
        {
            Check(PixieCapi.SessionStats(Handle, out var stats), "read the stats");
            return stats;
        }
    }

    public bool Paused
    {
        get => Stats.Paused != 0;
        set { Edits.RequireMutation(); Check(PixieCapi.SessionSetPaused(Handle, value ? 1 : 0), "pause or resume"); }
    }

    public double TimeScale
    {
        get => Stats.TimeScale;
        set { Edits.RequireMutation(); Check(PixieCapi.SessionSetTimeScale(Handle, value), "set the time scale"); }
    }

    // The component type holds a scenario: values the scene is built from.
    public bool IsScenario(int type) => (PixieCapi.TypeFlags(Handle, type) & 1u) != 0;
    public bool IsSingleton(int type) => (PixieCapi.TypeFlags(Handle, type) & 2u) != 0;
    public bool IsValueType(int type) => (PixieCapi.TypeFlags(Handle, type) & 4u) != 0;

    public unsafe string CollisionLayerName(int slot)
    {
        Check(PixieCapi.CollisionLayerName(Handle, slot, null, 0, out var required), "measure a collision layer name");
        var buffer = new byte[required];
        fixed (byte* output = buffer)
            Check(PixieCapi.CollisionLayerName(Handle, slot, output, buffer.Length, out _), "read a collision layer name");
        return System.Text.Encoding.UTF8.GetString(buffer, 0, required - 1);
    }

    public unsafe string LightLayerName(int slot)
    {
        Check(PixieCapi.LightLayerName(Handle, slot, null, 0, out var required), "measure a light layer name");
        var buffer = new byte[required];
        fixed (byte* output = buffer)
            Check(PixieCapi.LightLayerName(Handle, slot, output, buffer.Length, out _), "read a light layer name");
        return System.Text.Encoding.UTF8.GetString(buffer, 0, required - 1);
    }

    public void Resize(int width, int height) => Check(PixieCapi.SessionResize(Handle, width, height), "resize");
    public void Advance(double seconds)
    {
        var revision = RuntimeWorldRevision();
        try { Check(PixieCapi.SessionAdvance(Handle, seconds), "advance"); }
        finally { ObserveRuntimeWorld(revision); }
    }
    public void Step() {
        Edits.RequireMutation();
        var revision = RuntimeWorldRevision();
        try { Check(PixieCapi.SessionStep(Handle), "step"); }
        finally { ObserveRuntimeWorld(revision); }
    }
    /// <summary>Rebuilds the current native World after notifying binding subscribers.</summary>
    public void Reset()
    {
        Edits.RequireMutation();
        PrepareBindingsReplacement();
        Check(PixieCapi.SessionReset(Handle), "reset");
        ++BindingRevision;
        if (!Editing && DestinationCount > 1) RuntimeWorldReplaced?.Invoke();
    }

    public uint Render()
    {
        Check(PixieCapi.SessionRender(Handle, out var texture), "render");
        return texture;
    }

    internal void InputEvent(PixieInputEvent input) => Check(PixieCapi.InputEvent(Handle, in input), "send an ordered input event");
    internal record TriggerActionSource(string Id, string Action, string File, uint Line);

    internal TriggerActionSource[] ReadTriggerActionSources()
    {
        if (GameLibrary.TriggerActionSources == 0)
            throw new EngineException("Select an Engine SDK with trigger action source support to view C++ actions.");
        var read = (delegate* unmanaged[Cdecl]<nint, byte*, int, int*, PixieResult>)GameLibrary.TriggerActionSources;
        int length;
        Check(read(Handle, null, 0, &length), "measure trigger action sources");
        if (length < 1 || length > 65536) throw new EngineException("Trigger action source metadata exceeds the supported bound.");
        var bytes = new byte[length];
        fixed (byte* output = bytes) Check(read(Handle, output, bytes.Length, &length), "read trigger action sources");
        if (length < 1 || length > bytes.Length) throw new EngineException("Trigger action source metadata changed while reading.");
        using var document = System.Text.Json.JsonDocument.Parse(bytes.AsMemory(0, length - 1));
        return document.RootElement.EnumerateArray().Select(source => new TriggerActionSource(
            source.GetProperty("id").GetString()!, source.GetProperty("action").GetString()!,
            source.GetProperty("file").GetString()!, source.GetProperty("line").GetUInt32())).ToArray();
    }

    internal string ComponentSource(int type)
    {
        Check(PixieCapi.TypeSource(Handle, type, null, 0, out var length), "measure component source");
        if (length < 1 || length > 65536) throw new EngineException("Component source metadata exceeds the supported bound.");
        var bytes = new byte[length];
        fixed (byte* output = bytes) Check(PixieCapi.TypeSource(Handle, type, output, bytes.Length, out _), "read component source");
        return Encoding.UTF8.GetString(bytes, 0, length - 1);
    }

    public void Cursor(double x, double y) => Check(PixieCapi.InputCursor(Handle, x, y), "send the cursor");
    public void MouseButton(int button, bool down) => Check(PixieCapi.InputMouseButton(Handle, button, down ? 1 : 0), "send a button");
    public void Key(int key, bool down) => Check(PixieCapi.InputKey(Handle, key, down ? 1 : 0), "send a key");
    public void Scroll(double dx, double dy) => Check(PixieCapi.InputScroll(Handle, dx, dy), "send the scroll");

    // Live entities, oldest first.
    public uint[] Entities()
    {
        Check(PixieCapi.Entities(Handle, null, 0, out var count), "count the entities");
        var entities = new uint[count];
        fixed (uint* buffer = entities)
        {
            Check(PixieCapi.Entities(Handle, buffer, count, out _), "list the entities");
        }
        return entities;
    }

    public string EntityName(uint entity) => ReadString((b, n) => PixieCapi.EntityName(Handle, entity, b, n), "read a name");
    public bool IsAlive(uint entity) => PixieCapi.EntityAlive(Handle, entity) != 0;

    // Destroys an entity at once; false when it was already gone.
    public bool Destroy(uint entity)
    {
        Edits.RequireMutation();
        PrepareBindingsReplacement();
        var destroyed = Found(PixieCapi.EntityDestroy(Handle, entity), "destroy an entity");
        if (destroyed) ++BindingRevision;
        return destroyed;
    }

    // The camera: a point in view pixels in world units, and back.
    public (double X, double Y) ViewToWorld(double x, double y)
    {
        Check(PixieCapi.ViewToWorld(Handle, x, y, out var worldX, out var worldY), "turn a view point into world units");
        return (worldX, worldY);
    }

    public (double X, double Y) WorldToView(double x, double y)
    {
        Check(PixieCapi.WorldToView(Handle, x, y, out var viewX, out var viewY), "turn a world point into the view");
        return (viewX, viewY);
    }

    // Picking, in view pixels: the entity drawn under a point (widened by `tolerance` pixels), or null.
    public uint? Pick(double x, double y, double tolerance) =>
        Found(PixieCapi.Pick(Handle, x, y, tolerance, out var entity), "pick") ? entity : null;

    // The entities whose center lies in the box between two corners, oldest first.
    public uint[] PickBox(double x0, double y0, double x1, double y1)
    {
        Check(PixieCapi.PickBox(Handle, x0, y0, x1, y1, null, 0, out var count), "count the entities in a box");
        var entities = new uint[count];
        fixed (uint* buffer = entities)
        {
            Check(PixieCapi.PickBox(Handle, x0, y0, x1, y1, buffer, count, out _), "list the entities in a box");
        }
        return entities;
    }

    // Where a pickable entity was drawn by the last render, in view pixels; null for any other entity.
    public (double X, double Y, double Radius)? ViewBounds(uint entity) =>
        Found(PixieCapi.EntityViewBounds(Handle, entity, out var x, out var y, out var radius), "read an entity's bounds")
            ? (x, y, radius)
            : null;

    // Removes the particle nearest a point within `radius` pixels; false when none is that close.
    public bool RemoveParticleAt(double x, double y, double radius) {
        Edits.RequireMutation();
        return Found(PixieCapi.ParticleRemoveAt(Handle, x, y, radius), "remove a particle");
    }

    // Asks the game to create something at a point in view pixels; false when it creates nothing.
    public bool SpawnAt(double x, double y)
    {
        Edits.RequireMutation();
        Check(PixieCapi.SpawnAt(Handle, x, y, out var created), "spawn");
        return created != 0;
    }

    /// <summary>Counts types in this session's native reflection registry.</summary>
    public int TypeCount => PixieCapi.TypeCount(Handle);
    public string TypeName(int type) => ReadString((b, n) => PixieCapi.TypeName(Handle, type, b, n), "read a type name");
    public int TypeIndex(string name) => TypeIndices.TryGetValue(name, out var index) ? index : -1;
    public bool Has(uint entity, int type) => PixieCapi.EntityHas(Handle, entity, type) != 0;

    public int FieldIndex(int type, string field)
        => FindField(type, field) ?? throw new EngineException($"Type {TypeName(type)} has no field '{field}'.");

    internal int? FindField(int type, string field)
    {
        if (FieldIndices.TryGetValue((type, field), out var index))
            return index;

        var count = PixieCapi.FieldCount(Handle, type);
        for (var f = 0; f < count; f++)
        {
            if (ReadString((b, n) => PixieCapi.FieldName(Handle, type, f, b, n), "read a field name") == field)
            {
                FieldIndices[(type, field)] = f;
                return f;
            }
        }

        return null;
    }

    public int FieldCount(int type) => PixieCapi.FieldCount(Handle, type);

    public string FieldName(int type, int field) =>
        ReadString((b, n) => PixieCapi.FieldName(Handle, type, field, b, n), "read a field name");

    /// <summary>Reads descriptor flags, display options, and value metadata from the native registry.</summary>
    public PixieFieldInfo FieldInfo(int type, int field)
    {
        Check(PixieCapi.FieldInfo(Handle, type, field, out var info), "read a field's metadata");
        return info;
    }

    public string FieldText(int type, int field, PixieFieldText which) =>
        ReadString((b, n) => PixieCapi.FieldText(Handle, type, field, (int)which, b, n), "read a field's text");

    public string FieldGroup(int type, int field) => GameLibrary.SupportsFieldGroups
        ? ReadString((b, n) => PixieCapi.FieldGroup(Handle, type, field, b, n), "read a field's group")
        : "";

    internal bool FieldLocked(uint entity, int type, int field)
    {
        if (!GameLibrary.SupportsAuthoringTools) return false;
        Check(PixieCapi.FieldAuthoringLock(Handle, entity, type, field, out var locked), "read the project field lock");
        return locked != 0;
    }

    internal readonly record struct AuthoringCircle(double X, double Y, double Radius, double Diameter);
    internal AuthoringCircle? CircleGuide(uint entity)
    {
        if (!GameLibrary.SupportsAuthoringTools || !Editing) return null;
        Check(PixieCapi.AuthoringCircle(Handle, entity, out var x, out var y, out var radius, out var diameter),
            "read the project circle guide");
        return radius > 0.0 ? new AuthoringCircle(x, y, radius, diameter) : null;
    }

    public string EnumName(int type, int field, int value) =>
        ReadString((b, n) => PixieCapi.FieldEnumName(Handle, type, field, value, b, n), "read an enum name");

    public PixieValue Get(uint entity, int type, int field)
    {
        Check(PixieCapi.FieldGet(Handle, entity, type, field, out var value), "read a field");
        return value;
    }

    public void Set(uint entity, int type, int field, PixieValue value)
    {
        Edits.RequireMutation();
        Check(PixieCapi.FieldSet(Handle, entity, type, field, in value), "write a field");
    }

    // A text field, such as a sprite's image path.
    public string GetText(uint entity, int type, int field)
    {
        Check(PixieCapi.FieldGetText(Handle, entity, type, field, null, 0, out var length), "measure a text field");
        var buffer = new byte[length + 1];
        fixed (byte* text = buffer)
        {
            Check(PixieCapi.FieldGetText(Handle, entity, type, field, text, buffer.Length, out _), "read a text field");
        }

        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    public void SetText(uint entity, int type, int field, string text) {
        Edits.RequireMutation();
        Check(PixieCapi.FieldSetText(Handle, entity, type, field, text), "write a text field");
    }

    // A list of points, such as a path's.
    public (double X, double Y)[] GetPoints(uint entity, int type, int field)
    {
        Check(PixieCapi.FieldGetPoints(Handle, entity, type, field, null, 0, out var count), "count the points of a field");
        var xy = new double[count * 2];
        fixed (double* buffer = xy)
        {
            Check(PixieCapi.FieldGetPoints(Handle, entity, type, field, buffer, count, out _), "read the points of a field");
        }

        return Enumerable.Range(0, count).Select(i => (xy[i * 2], xy[i * 2 + 1])).ToArray();
    }

    public void SetPoints(uint entity, int type, int field, IReadOnlyList<(double X, double Y)> points)
    {
        Edits.RequireMutation();
        var xy = points.SelectMany(p => new[] { p.X, p.Y }).ToArray();
        fixed (double* buffer = xy)
        {
            Check(PixieCapi.FieldSetPoints(Handle, entity, type, field, buffer, points.Count), "write the points of a field");
        }
    }

    // The line a path was last drawn along, in view pixels; null for an entity without a path.
    public (double X, double Y)[]? ViewPath(uint entity)
    {
        if (!Found(PixieCapi.EntityViewPath(Handle, entity, null, 0, out var count), "read a path's line"))
            return null;
        var xy = new double[count * 2];
        fixed (double* buffer = xy)
        {
            Check(PixieCapi.EntityViewPath(Handle, entity, buffer, count, out _), "read a path's line");
        }

        return Enumerable.Range(0, count).Select(i => (xy[i * 2], xy[i * 2 + 1])).ToArray();
    }

    // The four corners of a sprite's rectangle as last drawn, in view pixels (the image's top-left,
    // top-right, bottom-right, bottom-left); null for an entity without a sprite.
    public (double X, double Y)[]? ViewQuad(uint entity)
    {
        var corners = stackalloc double[8];
        if (!Found(PixieCapi.EntityViewQuad(Handle, entity, corners), "read a sprite's rectangle"))
            return null;
        return [(corners[0], corners[1]), (corners[2], corners[3]), (corners[4], corners[5]), (corners[6], corners[7])];
    }

    // An image as a sprite names it: the session's texture of it and its size, or the reason it cannot
    // be read.
    public (uint Texture, int Width, int Height)? Image(string path, out string? problem)
    {
        problem = null;
        var result = PixieCapi.Image(Handle, path, out var texture, out var width, out var height);
        if (result == PixieResult.ErrorIo)
        {
            problem = LastError();
            return null;
        }

        Check(result, "read an image");
        return (texture, width, height);
    }

    private static string LastError()
    {
        var length = PixieCapi.LastError(null, 0);
        var capacity = Math.Min(Math.Max(1, length + 1), 4 * 1024 * 1024);
        var buffer = new byte[capacity];
        fixed (byte* text = buffer) PixieCapi.LastError(text, capacity);
        var result = Encoding.UTF8.GetString(buffer, 0, Math.Min(length, capacity - 1));
        return length >= capacity ? result + " [native error text truncated at 4 MiB]" : result;
    }

    // Ok is true, not found is false, and anything else throws.
    private static bool Found(PixieResult result, string what)
    {
        if (result == PixieResult.ErrorNotFound)
            return false;
        Check(result, what);
        return true;
    }

    internal static void Check(PixieResult result, string what)
    {
        if (result != PixieResult.Ok)
        {
            var error = LastError();
            throw new EngineException($"Could not {what}: {result}, {error}", result, error);
        }
    }

    private delegate PixieResult StringReader(byte* buffer, int capacity);

    private static string ReadString(StringReader read, string what)
    {
        var buffer = stackalloc byte[256];
        Check(read(buffer, 256), what);
        return Encoding.UTF8.GetString(buffer, new ReadOnlySpan<byte>(buffer, 256).IndexOf((byte)0));
    }
}
