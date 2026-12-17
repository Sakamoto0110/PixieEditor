using System.Numerics;
using System.Text.Json;
using Hexa.NET.ImGui;
using PixieEditor.Native;

namespace PixieEditor.Ui;

internal sealed partial class InspectorPanel
{
    private sealed record ButtonAppearance(Vector3 Tint, string Label, string Action);
    private readonly Dictionary<string, (ButtonAppearance Saved, ButtonAppearance Draft)> ButtonDrafts = [];
    private (long Revision, uint Entity, string Model)? ButtonDraftOwner;

    private void DrawModelAssembly(uint entity, int type)
    {
        var model = session.GetText(entity, type, session.FieldIndex(type, "model"));
        if (model.Length == 0 || !ImGui.TreeNode("Model assembly")) return;
        try
        {
            var owner = (session.BindingRevision, entity, model);
            if (ButtonDraftOwner != owner)
            {
                ButtonDrafts.Clear();
                ButtonDraftOwner = owner;
            }
            using var assembly = session.ModelAssembly(entity);
            var data = assembly.RootElement;
            var sockets = data.GetProperty("sockets");
            if (sockets.GetArrayLength() != 0 && ImGui.TreeNodeEx("Sockets", ImGuiTreeNodeFlags.DefaultOpen))
            {
                foreach (var socket in sockets.EnumerateArray()) DrawModelSocket(entity, socket);
                ImGui.TreePop();
            }
            if (ImGui.TreeNode("Node hierarchy"))
            {
                var nodes = data.GetProperty("nodes").EnumerateArray().ToArray();
                var children = nodes.Select((node, index) => (Node: node, Index: index))
                    .ToLookup(item => item.Node.GetProperty("parent") is { ValueKind: JsonValueKind.Number } parent
                        ? parent.GetInt32() : -1);
                void Branch(int parent)
                {
                    foreach (var (node, index) in children[parent])
                    {
                        var name = node.GetProperty("name").GetString();
                        ImGui.PushID(index);
                        var flags = children.Contains(index) ? ImGuiTreeNodeFlags.None :
                            ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;
                        if (ImGui.TreeNodeEx(string.IsNullOrEmpty(name) ? "(unnamed)" : name, flags) &&
                            children.Contains(index))
                        {
                            Branch(index);
                            ImGui.TreePop();
                        }
                        ImGui.PopID();
                    }
                }
                Branch(-1);
                ImGui.TreePop();
            }
        }
        catch (EngineException error)
        {
            ImGui.TextWrapped(error.Message);
        }
        finally
        {
            ImGui.TreePop();
        }
    }

    private void DrawModelSocket(uint entity, JsonElement data)
    {
        var id = data.GetProperty("id").GetString()!;
        var shape = data.GetProperty("shape").GetString();
        var occupied = data.GetProperty("occupied").GetBoolean();
        var occupancy = data.GetProperty("occupancy").GetString();
        var canInstall = data.GetProperty("canInstall").GetBoolean();
        if (!ImGui.TreeNode($"{id} ({shape}, {(occupied ? "occupied" : "vacant")})###{id}")) return;

        void Change(string label, object request)
        {
            recorder.Close();
            authoring.Change([entity], label, target => session.EditModelButton(target, request));
        }

        ImGui.BeginDisabled(!session.Editing || session.Edits.IsBlocked);
        try
        {
            var outline = data.GetProperty("outlineVisible").GetBoolean();
            if (ImGui.Checkbox("Show slot outline", ref outline))
                Change($"outline of {id}", new { socket = id, operation = "outline", visible = outline });
            ImGui.BeginDisabled(!occupied && !canInstall);
            if (ImGui.Button(occupied ? "Remove button" : "Install button"))
                Change($"occupancy of {id}", new { socket = id, operation = occupied ? "remove" : "install" });
            ImGui.EndDisabled();
            if (occupancy != "default")
            {
                ImGui.SameLine();
                if (ImGui.Button("Use asset default"))
                    Change($"occupancy of {id}", new { socket = id, operation = "inherit" });
            }
            if (!canInstall) ImGui.TextWrapped(data.GetProperty("problem").GetString()!);
            if (occupied && canInstall)
            {
                var rgb = data.GetProperty("tint");
                var saved = new ButtonAppearance(new Vector3(rgb[0].GetSingle(), rgb[1].GetSingle(), rgb[2].GetSingle()),
                    data.GetProperty("label").GetString()!, data.GetProperty("action").GetString()!);
                var draft = ButtonDrafts.TryGetValue(id, out var entry) && entry.Saved == saved ? entry.Draft : saved;
                var (tint, label, action) = draft;
                ImGui.ColorEdit3("Cap tint", ref tint);
                ImGui.InputText("Top label", ref label, 49);
                ImGui.InputText("Action ID", ref action, 129);
                draft = new(tint, label, action);
                ButtonDrafts[id] = (saved, draft);
                ImGui.BeginDisabled(draft == saved);
                if (ImGui.Button("Apply appearance"))
                    Change($"appearance of {id}", new { socket = id, operation = "appearance",
                        tint = new[] { tint.X, tint.Y, tint.Z }, label, action });
                ImGui.EndDisabled();
            }
            if (data.GetProperty("overridden").GetBoolean() && ImGui.SmallButton("Reset slot"))
                Change($"reset of {id}", new { socket = id, operation = "reset" });
        }
        finally
        {
            ImGui.EndDisabled();
        }

        if (occupied && canInstall && !session.Edits.IsBlocked && ImGui.Button("Test press"))
        {
            try { session.EditModelButton(entity, new { socket = id, operation = "press" }); }
            catch (EngineException error) { Status.Show(error.Message, error: true); }
        }
        ImGui.TreePop();
    }
}
