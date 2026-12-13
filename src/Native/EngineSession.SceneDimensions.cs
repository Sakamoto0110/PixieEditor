using System.Runtime.InteropServices;

namespace PixieEditor.Native;

internal enum SceneDimension { Legacy, TwoD, ThreeD }

public sealed unsafe partial class EngineSession
{
    [DllImport(PixieCapi.Library, EntryPoint = "pixie_scene_dimension_get", CallingConvention = CallingConvention.Cdecl)]
    private static extern PixieResult ReadWorldDimension(nint session, out SceneDimension dimension);

    [DllImport(PixieCapi.Library, EntryPoint = "pixie_scene_dimension_set", CallingConvention = CallingConvention.Cdecl)]
    private static extern PixieResult WriteWorldDimension(nint session, SceneDimension dimension);

    [DllImport(PixieCapi.Library, EntryPoint = "pixie_project_create_with_dimension", CallingConvention = CallingConvention.Cdecl)]
    private static extern PixieResult CreateTypedProject([MarshalAs(UnmanagedType.LPUTF8Str)] string folder, SceneDimension dimension);

    [DllImport(PixieCapi.Library, EntryPoint = "pixie_project_destination_create_with_dimension", CallingConvention = CallingConvention.Cdecl)]
    private static extern PixieResult CreateTypedDestination(nint session,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, SceneDimension dimension, out ulong id);

    internal SceneDimension WorldDimension
    {
        get
        {
            if (!GameLibrary.SupportsSceneDimensions) return SceneDimension.Legacy;
            Check(ReadWorldDimension(Handle, out var dimension), "read the world dimension");
            return dimension;
        }
    }

    internal bool AllowsWorld2D => WorldDimension != SceneDimension.ThreeD;
    internal bool AllowsWorld3D => WorldDimension != SceneDimension.TwoD;

    internal static void CreateProject(string folder, SceneDimension dimension)
    {
        if (GameLibrary.SupportsSceneDimensions && dimension != SceneDimension.Legacy)
        {
            CheckVersion();
            Check(CreateTypedProject(folder, dimension), "create the project");
        }
        else if (dimension == SceneDimension.ThreeD)
            throw new EngineException("Select an Engine SDK with typed 3D Worlds.");
        else
            CreateProject(folder);
    }

    internal void SetWorldDimension(SceneDimension dimension)
    {
        Edits.RequireMutation();
        PrepareBindingsReplacement();
        Check(WriteWorldDimension(Handle, dimension), "set the world dimension");
        ++BindingRevision;
    }

    internal void RestoreWorldDimensionHistory(string snapshot)
    {
        Edits.RequireMutation();
        PrepareBindingsReplacement();
        RestoreAuthoredDocument(snapshot);
    }
}
