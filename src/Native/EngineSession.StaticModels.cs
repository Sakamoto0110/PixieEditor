using System.Runtime.InteropServices;
using System.Text.Json;

namespace PixieEditor.Native;

internal enum ViewportDimension { Automatic, TwoD, ThreeD }

public sealed unsafe partial class EngineSession
{
    [DllImport(PixieCapi.Library, EntryPoint = "pixie_viewport_captures_pointer", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ReadPointerCapture(nint session);

    internal bool CapturesPointer => GameLibrary.SupportsPointerCapture && ReadPointerCapture(Handle) != 0;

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

    [DllImport(PixieCapi.Library, EntryPoint = "pixie_viewport_has_static_models", CallingConvention = CallingConvention.Cdecl)]
    private static extern int HasStaticModels(nint session);

    [DllImport(PixieCapi.Library, EntryPoint = "pixie_viewport_frame_static_models", CallingConvention = CallingConvention.Cdecl)]
    private static extern PixieResult FrameModels(nint session);

    [DllImport(PixieCapi.Library, EntryPoint = "pixie_viewport_dimension_get", CallingConvention = CallingConvention.Cdecl)]
    private static extern PixieResult ReadViewportDimension(nint session, out ViewportDimension choice, out ViewportDimension resolved);

    [DllImport(PixieCapi.Library, EntryPoint = "pixie_viewport_dimension_set", CallingConvention = CallingConvention.Cdecl)]
    private static extern PixieResult WriteViewportDimension(nint session, ViewportDimension choice);

    internal (ViewportDimension Choice, ViewportDimension Resolved) ViewportDimensions
    {
        get
        {
            if (!GameLibrary.SupportsViewportDimension) return (ViewportDimension.Automatic, ViewportDimension.TwoD);
            Check(ReadViewportDimension(Handle, out var choice, out var resolved), "read the viewport dimension");
            return (choice, resolved);
        }
    }

    internal void SelectViewportDimension(ViewportDimension choice)
    {
        if (GameLibrary.SupportsViewportDimension)
            Check(WriteViewportDimension(Handle, choice), "select the viewport dimension");
    }

    internal bool CanFrameStaticModels => Editing && GameLibrary.SupportsModelFraming && HasStaticModels(Handle) != 0;

    internal void FrameStaticModels() => Check(FrameModels(Handle), "frame the 3D models");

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
