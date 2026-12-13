using Hexa.NET.ImGui;
using PixieEditor.Editing;
using PixieEditor.Native;

namespace PixieEditor.Ui;

// World or Scene entities, oldest first, by name or number. A click chooses one, Ctrl + click adds or
// takes out one, and Shift + click chooses the range from the last one clicked. Only the rows in view
// ask the engine for a name, so a World of thousands stays cheap to list. Create entity adds one to
// the scene at the origin, with a transform and a circle so it shows, and chooses it.
internal sealed class EntitiesPanel(EngineSession session, Selection selection, Authoring authoring)
{
    // EnTT's 32-bit entity: the low 20 bits are the index, the rest the version.
    private const uint IndexMask = 0xFFFFF;
    private enum SceneKind { Unchosen, Scope, Independent }
    private string NewSceneName = "";
    private SceneKind NewSceneKind;
    private SceneDimension NewSceneDimension;
    private ulong? ListedScope;
    private readonly Dictionary<ulong, ulong?> EditScopeFilters = [];
    private ulong ListedDestination;
    private bool ListingPlay;
    private long ListedPlayRevision;
    private (EngineSession.Destination Target, PixieSceneEditToken Token)? PendingDestination;
    private ulong RenamingDestination;
    private string DestinationName = "";

    public void Draw()
    {
        if (ImGui.Begin("Entities"))
        {
            RefreshListedScope();
            DrawScenes();
            DrawDestinations();
            var entities = ListedEntities(out var sceneName);
            var parenting = session.HasParenting;
            var selectedRoots = new HashSet<uint>();
            if (parenting)
            {
                var links = session.ParentLinks(entities);
                selectedRoots.UnionWith(selection.Items.Select(entity => Authoring.HierarchyRoot(entity, links)));
                entities = entities.Where(entity => !links.ContainsKey(entity)).ToArray();
            }
            if (ImGui.Button("+ Create")) ImGui.OpenPopup("entity-presets");
            if (ImGui.BeginPopup("entity-presets"))
            {
                ImGui.TextDisabled("CREATE ENTITY");
                var allows2D = session.AllowsWorld2D;
                if (ImGui.MenuItem(allows2D ? "Basic shape" : "Empty entity") && authoring.CreateEntity() != null) ListedScope = null;
                if (allows2D && session.TypeIndex("RenderMaterial2D") >= 0 && session.TypeIndex("PhysicsMaterial2D") >= 0)
                {
                    if (ImGui.MenuItem("Glass material") && authoring.CreateGlassMaterial() != null) ListedScope = null;
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Creates reusable render and physics materials for sprites and colliders.");
                }
                if (allows2D && session.TypeIndex("Collider2D") >= 0)
                {
                    ImGui.Separator(); ImGui.TextDisabled("PHYSICS PRESETS");
                    foreach (var (kind, label) in Authoring.PhysicsPresets)
                    {
                        if (kind == PhysicsPreset.World) { ImGui.Separator(); ImGui.TextDisabled("SETTINGS"); }
                        if (ImGui.MenuItem(label) && authoring.CreatePhysicsEntity(kind) != null) ListedScope = null;
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip(Description(kind));
                    }
                }
                ImGui.EndPopup();
            }
            ImGui.SameLine();
            ImGui.TextDisabled(sceneName != null ? $"{entities.Length} in {sceneName}"
                : parenting ? $"{entities.Length} roots" : $"{entities.Length} total");
            if (selection.Items.Count > 0) ImGui.TextDisabled($"{selection.Items.Count} selected");
            ImGui.Separator();

            if (ImGui.BeginChild("##list"))
            {
                var line = ImGui.GetTextLineHeightWithSpacing();
                var first = Math.Clamp((int)(ImGui.GetScrollY() / line), 0, entities.Length);
                var last = Math.Min(entities.Length, first + (int)(ImGui.GetWindowHeight() / line) + 2);

                ImGui.Dummy(new System.Numerics.Vector2(1, first * line));
                for (var i = first; i < last; i++)
                {
                    var id = entities[i];
                    var name = session.EntityName(id);
                    var label = name.Length > 0 ? $"{name}  #{id & IndexMask}##{id}" : $"#{id & IndexMask}##{id}";
                    if (ImGui.Selectable(label, parenting ? selectedRoots.Contains(id) : selection.Contains(id)))
                        Click(entities, id);
                }

                ImGui.Dummy(new System.Numerics.Vector2(1, (entities.Length - last) * line));
            }

            ImGui.EndChild();
        }

        ImGui.End();
    }

    internal uint[] ListedEntities(out string? sceneName)
    {
        RefreshListedScope();
        if (selection.IsWorld || session.ProjectFolder == null)
            ListedScope = null;
        else if (selection.Scope is { } inspectedScope)
            ListedScope = inspectedScope;

        sceneName = null;
        var entities = session.Entities();
        if (ListedScope is not { } scopeId) return entities;

        var scope = session.SceneScopes().FirstOrDefault(entry => entry.Id == scopeId);
        if (scope.Id == 0)
        {
            ListedScope = null;
            return entities;
        }

        sceneName = scope.Name;
        return Array.FindAll(entities, entity => session.EntityScope(entity) == scopeId);
    }

    private void RefreshListedScope()
    {
        if (session.DestinationCount <= 1) return;
        var id = session.ActiveDestinationId;
        var playing = !session.Editing;
        var revision = session.BindingRevision;
        if (id == ListedDestination && playing == ListingPlay && (!playing || revision == ListedPlayRevision)) return;
        if (!ListingPlay) EditScopeFilters[ListedDestination] = ListedScope;
        ListedScope = playing ? null : EditScopeFilters.GetValueOrDefault(id);
        ListedDestination = id;
        ListingPlay = playing;
        ListedPlayRevision = revision;
    }

    private void DrawScenes()
    {
        if (authoring.Scenes is not { } scenes || session.ProjectFolder == null) return;
        var hasScopes = session.SceneFormatVersion != 3;
        if (!hasScopes && !session.SupportsIndependentScenes) return;
        if (!ImGui.CollapsingHeader("Scenes", ImGuiTreeNodeFlags.DefaultOpen)) return;
        if (hasScopes)
        {
            var defaults = session.ActiveDestinationId == 0 ? "World properties" : "Scene properties";
            if (ImGui.Selectable($"{defaults}##world", selection.IsWorld)) selection.SetWorld();
            foreach (var scope in session.SceneScopes())
                if (ImGui.Selectable($"{scope.Name}##scope-{scope.Id:x16}",
                    !selection.IsWorld && (selection.Scope ?? ListedScope) == scope.Id)) scenes.Select(scope.Id);
        }
        var problem = hasScopes ? scenes.UnavailableReason : null;
        if (problem != null) ImGui.TextWrapped(problem);
        if (scenes.NeedsConversion)
        {
            ImGui.BeginDisabled(problem != null || scenes.HasPending);
            if (ImGui.Button("Convert to v2...")) ImGui.OpenPopup("Convert scene format");
            ImGui.EndDisabled();
            if (ImGui.BeginPopupModal("Convert scene format", ImGuiWindowFlags.AlwaysAutoResize))
            {
                ImGui.TextWrapped("Save the current World as v2 to enable Scene authoring? Current unsaved edits will be saved. The original file is preserved as .v1-backup. Undo does not restore the old file format.");
                if (ImGui.Button("Convert and save")) { scenes.Queue("convert"); ImGui.CloseCurrentPopup(); }
                ImGui.SameLine();
                if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
            }
        }
        const string newScenePopup = "New Scene";
        var canCreateScope = hasScopes && problem == null && !scenes.NeedsConversion && !scenes.HasPending;
        var canCreateDestination = session.SupportsIndependentScenes && session.Editing && !scenes.HasPending;
        ImGui.BeginDisabled(!canCreateScope && !canCreateDestination);
        if (ImGui.Button("New Scene..."))
        {
            NewSceneName = "";
            NewSceneKind = canCreateScope ? SceneKind.Scope : SceneKind.Unchosen;
            NewSceneDimension = session.WorldDimension == SceneDimension.ThreeD ? SceneDimension.ThreeD : SceneDimension.TwoD;
            ImGui.OpenPopup(newScenePopup);
        }
        ImGui.EndDisabled();
        if (ImGui.BeginPopupModal(newScenePopup, ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
            ImGui.SetNextItemWidth(280);
            var enter = ImGui.InputTextWithHint("##new-scene-name", "Scene name", ref NewSceneName, 257,
                ImGuiInputTextFlags.EnterReturnsTrue);
            if (session.SupportsIndependentScenes)
            {
                ImGui.BeginDisabled(!canCreateScope);
                if (ImGui.RadioButton("Legacy scope (shared World)", NewSceneKind == SceneKind.Scope)) NewSceneKind = SceneKind.Scope;
                ImGui.EndDisabled();
                ImGui.BeginDisabled(!canCreateDestination);
                if (ImGui.RadioButton("Independent Scene (separate playable destination)", NewSceneKind == SceneKind.Independent))
                    NewSceneKind = SceneKind.Independent;
                ImGui.EndDisabled();
            }
            if (NewSceneKind == SceneKind.Independent && GameLibrary.SupportsSceneDimensions)
            {
                if (ImGui.RadioButton("2D world", NewSceneDimension == SceneDimension.TwoD)) NewSceneDimension = SceneDimension.TwoD;
                ImGui.SameLine();
                if (ImGui.RadioButton("3D world", NewSceneDimension == SceneDimension.ThreeD)) NewSceneDimension = SceneDimension.ThreeD;
            }
            var canCreate = !string.IsNullOrWhiteSpace(NewSceneName) && (NewSceneKind switch
            {
                SceneKind.Scope => canCreateScope,
                SceneKind.Independent => canCreateDestination,
                _ => false
            });
            if (enter && !canCreate) ImGui.SetKeyboardFocusHere(-1);
            ImGui.BeginDisabled(!canCreate);
            var create = ImGui.Button("Create");
            ImGui.EndDisabled();
            ImGui.SameLine();
            var cancel = ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape, false);
            if (cancel)
                ImGui.CloseCurrentPopup();
            else if (canCreate && (enter || create))
            {
                scenes.Queue(NewSceneKind == SceneKind.Independent ? "create-destination" : "create",
                    name: NewSceneName, dimension: NewSceneDimension);
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        if (scenes.HasPending) ImGui.TextDisabled("Waiting for the current gesture to finish...");
        ImGui.Separator();
    }

    private void DrawDestinations()
    {
        if (authoring.Scenes is not { } scenes || !session.Editing || session.DestinationCount <= 1) return;
        var destinations = session.Destinations();
        var activeId = session.ActiveDestinationId;
        var active = destinations.Single(destination => destination.Id == activeId);
        const string switchPopup = "Switch playable destination";
        const string renamePopup = "Rename independent Scene";
        EngineSession.Destination? requested = null;
        ImGui.TextDisabled("Authoring destination");
        ImGui.BeginDisabled(!scenes.CanSwitchDestination || scenes.HasPending);
        try
        {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            if (ImGui.BeginCombo("##authoring-destination", active.Label))
            {
                foreach (var destination in destinations)
                {
                    if (ImGui.Selectable($"{destination.Label}###destination-{destination.Id:x16}", destination.Id == active.Id)
                        && destination.Id != active.Id)
                        requested = destination;
                }
                ImGui.EndCombo();
            }
        }
        finally { ImGui.EndDisabled(); }
        if (requested is { } target)
        {
            if (session.Unsaved)
            {
                PendingDestination = (target, session.ProjectRevision());
                ImGui.OpenPopup(switchPopup);
            }
            else scenes.Queue("select-destination", target.Id);
        }
        if (active.Id != 0 && ImGui.Button("Rename independent Scene..."))
        {
            RenamingDestination = active.Id;
            DestinationName = active.Name;
            ImGui.OpenPopup(renamePopup);
        }
        if (ImGui.BeginPopupModal(switchPopup, ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (PendingDestination is { } pending)
            {
                ImGui.TextWrapped($"Save changes to {active.Label} and open {pending.Target.Label}?");
                var current = pending.Token.Equals(session.ProjectRevision());
                if (!current) ImGui.TextDisabled("The authored state changed. Cancel and select the destination again.");
                ImGui.BeginDisabled(!current || !scenes.CanSwitchDestination || scenes.HasPending);
                var save = ImGui.Button("Save and switch");
                ImGui.EndDisabled();
                ImGui.SameLine();
                var cancel = ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape, false);
                if (cancel || save)
                {
                    if (!cancel) scenes.Queue("save-switch-destination", pending.Target.Id);
                    PendingDestination = null;
                    ImGui.CloseCurrentPopup();
                }
            }
            ImGui.EndPopup();
        }
        if (ImGui.BeginPopupModal(renamePopup, ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
            var enter = ImGui.InputTextWithHint("##destination-name", "Scene name", ref DestinationName, 257,
                ImGuiInputTextFlags.EnterReturnsTrue);
            var canRename = active.Id == RenamingDestination && !scenes.HasPending && !string.IsNullOrWhiteSpace(DestinationName);
            ImGui.BeginDisabled(!canRename);
            var rename = ImGui.Button("Rename");
            ImGui.EndDisabled();
            ImGui.SameLine();
            var cancel = ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape, false);
            if (cancel || canRename && (enter || rename))
            {
                if (!cancel) scenes.Queue("rename-destination", RenamingDestination, DestinationName);
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        ImGui.Separator();
    }

    private static string Description(PhysicsPreset preset) => preset switch
    {
        PhysicsPreset.Character => "A body and character motor starter. Supply movement logic in your project Behaviours.",
        PhysicsPreset.Static => "A stationary obstacle with collision geometry.",
        PhysicsPreset.Dynamic => "A dynamic box affected by physics.",
        PhysicsPreset.Compound => "A dynamic body with multiple collider shapes.",
        PhysicsPreset.Kinematic => "A body moved explicitly by game logic.",
        PhysicsPreset.Sensor => "A sensor region for detecting overlaps.",
        _ => "Select or create the scene's physics settings."
    };

    private void Click(uint[] entities, uint id)
    {
        var io = ImGui.GetIO();
        if (io.KeyCtrl)
        {
            selection.Toggle(id);
        }
        else if (io.KeyShift && selection.Anchor is { } anchor && Array.IndexOf(entities, anchor) is var from and >= 0)
        {
            var to = Array.IndexOf(entities, id);
            // The range keeps its start, so a second Shift + click moves only its end.
            selection.Set(entities[Math.Min(from, to)..(Math.Max(from, to) + 1)], anchor);
        }
        else
        {
            selection.Set(id);
        }
    }

    // The first entity with this name, for choosing one from the command line.
    public uint? Find(string name) => session.Entities().Cast<uint?>().FirstOrDefault(id => session.EntityName(id!.Value) == name);
}

