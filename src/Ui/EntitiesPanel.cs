using Hexa.NET.ImGui;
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
    private string NewSceneName = "";
    private ulong? ListedScope;

    public void Draw()
    {
        if (ImGui.Begin("Entities"))
        {
            DrawScenes();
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
                if (ImGui.MenuItem("Basic shape") && authoring.CreateEntity() != null) ListedScope = null;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("A visible circle created directly in World. Choose its Scene membership in the Inspector.");
                if (session.TypeIndex("RenderMaterial2D") >= 0 && session.TypeIndex("PhysicsMaterial2D") >= 0)
                {
                    if (ImGui.MenuItem("Glass material") && authoring.CreateGlassMaterial() != null) ListedScope = null;
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Creates reusable render and physics materials for sprites and colliders.");
                }
                if (session.TypeIndex("Collider2D") >= 0)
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

    private void DrawScenes()
    {
        if (authoring.Scenes is not { } scenes || session.ProjectFolder == null) return;
        if (session.SceneFormatVersion == 3) return;
        if (!ImGui.CollapsingHeader("Scenes", ImGuiTreeNodeFlags.DefaultOpen)) return;
        if (ImGui.Selectable("World properties##world", selection.IsWorld)) selection.SetWorld();
        foreach (var scope in session.SceneScopes())
            if (ImGui.Selectable($"{scope.Name}##scope-{scope.Id:x16}",
                !selection.IsWorld && (selection.Scope ?? ListedScope) == scope.Id)) scenes.Select(scope.Id);
        var problem = scenes.UnavailableReason;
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
        var creationBlocked = problem != null || scenes.NeedsConversion || scenes.HasPending;
        ImGui.BeginDisabled(creationBlocked);
        if (ImGui.Button("New Scene..."))
        {
            NewSceneName = "";
            ImGui.OpenPopup(newScenePopup);
        }
        ImGui.EndDisabled();
        if (ImGui.BeginPopupModal(newScenePopup, ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
            ImGui.SetNextItemWidth(280);
            var enter = ImGui.InputTextWithHint("##new-scene-name", "Scene name", ref NewSceneName, 257,
                ImGuiInputTextFlags.EnterReturnsTrue);
            var canCreate = !creationBlocked && !string.IsNullOrWhiteSpace(NewSceneName);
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
                scenes.Queue("create", name: NewSceneName);
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        if (scenes.HasPending) ImGui.TextDisabled("Waiting for the current gesture to finish...");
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
