using System.Text;
using Hexa.NET.ImGui;

namespace PixieEditor.Ui;

internal static unsafe class PrefabDrag
{
    private const string Type = "PIXIE_PREFAB";

    internal static void Source(string path)
    {
        if (!ImGui.BeginDragDropSource(ImGuiDragDropFlags.None)) return;
        try
        {
            var payload = Encoding.UTF8.GetBytes(path);
            fixed (byte* bytes = payload)
                ImGui.SetDragDropPayload(Type, bytes, (nuint)payload.Length, ImGuiCond.Once);
            ImGui.TextUnformatted(Path.GetFileName(path));
        }
        finally { ImGui.EndDragDropSource(); }
    }

    internal static string? Target()
    {
        if (!ImGui.BeginDragDropTarget()) return null;
        try
        {
            var payload = ImGui.AcceptDragDropPayload(Type);
            return payload.Handle == null || !payload.Delivery || payload.DataSize <= 0
                ? null : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(payload.Data, payload.DataSize));
        }
        finally { ImGui.EndDragDropTarget(); }
    }
}
