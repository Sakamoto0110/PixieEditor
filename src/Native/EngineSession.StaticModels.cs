using System.Runtime.InteropServices;
using System.Text.Json;

namespace PixieEditor.Native;

public sealed unsafe partial class EngineSession
{
    [DllImport(PixieCapi.Library, EntryPoint = "pixie_glb_validate", CallingConvention = CallingConvention.Cdecl)]
    private static extern PixieResult ValidateGlb([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(PixieCapi.Library, EntryPoint = "pixie_project_reimport_glb", CallingConvention = CallingConvention.Cdecl)]
    private static extern PixieResult ReimportGlb(nint session,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string staged);

    [DllImport(PixieCapi.Library, EntryPoint = "pixie_model_assembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern PixieResult ReadAssembly(nint session, uint entity,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? socket, byte* buffer, int capacity, out int length);

    [DllImport(PixieCapi.Library, EntryPoint = "pixie_model_button_edit", CallingConvention = CallingConvention.Cdecl)]
    private static extern PixieResult EditButton(nint session, uint entity,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string request);

    internal JsonDocument ModelAssembly(uint entity)
    {
        Check(ReadAssembly(Handle, entity, null, null, 0, out var length), "measure the assembly");
        var data = new byte[length + 1];
        fixed (byte* buffer = data)
            Check(ReadAssembly(Handle, entity, null, buffer, data.Length, out length), "read the assembly");
        return JsonDocument.Parse(data.AsMemory(0, length));
    }

    internal void EditModelButton(uint entity, object request)
    {
        Edits.RequireMutation();
        Check(EditButton(Handle, entity, JsonSerializer.Serialize(request)), "edit the socket");
    }

    internal static void ValidateStaticModel(string file)
    {
        if (!GameLibrary.SupportsStaticModels)
            throw new EngineException("Select an Engine SDK with static GLB support.");
        Check(ValidateGlb(file), "validate the static GLB");
    }

    internal void ReimportStaticModel(string path, string staged)
    {
        Edits.RequireMutation();
        if (!GameLibrary.SupportsStaticModels)
            throw new EngineException("Select an Engine SDK with static GLB support.");
        Check(ReimportGlb(Handle, path, staged), $"reimport {path}");
    }
}
