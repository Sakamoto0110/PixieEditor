using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace PixieEditor.Native;

// Resolves the C API to the shared engine and selects a development game's module.
// The Engine SDK is pinned for the process. Project sessions can own their own modules.
internal static class GameLibrary
{
    private static string? Path;
    private static string? ProjectModule;
    private static bool ResolverInstalled;
    private static bool LoadSucceeded;
    private static nint EngineHandle;
    private static readonly List<nint> SystemRuntimeHandles = [];
    internal static EngineSdk? Selection { get; private set; }

    internal static void SelectSdk(EngineSdk sdk)
    {
        if (Path != null && Selection is { } selected &&
            (!selected.Root.Equals(sdk.Root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                selected.BuildId != sdk.BuildId || selected.ManifestSha256 != sdk.ManifestSha256))
            throw new EngineException("Restart the editor to change the SDK after a library load attempt.");
        Selection = sdk;
    }

    // The engine's library for a project without code.
    public const string SceneGame = "pixie-scene";

    public static string Loaded => LoadSucceeded ? ProjectModule ?? Path! : throw new InvalidOperationException("No game library is loaded.");
    public static bool IsLoaded => LoadSucceeded;
    internal static string? LoadedSdkVersion { get; private set; }
    internal static bool SupportsFieldGroups { get; private set; }
    internal static bool SupportsAuthoringTools { get; private set; }
    internal static nint TriggerActionSources { get; private set; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate PixieResult OpenModuleProject(int width, int height,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint handle);
    internal static OpenModuleProject? OpenProjectModule { get; private set; }

    internal static void PublishProjectModule(string path)
    {
        // Existing sessions lease their own module; retire the startup default before destroying the old session.
        if (ProjectModule == null) EngineSession.Check(PixieCapi.ModuleLoad(null), "retire the startup module default");
        ProjectModule = path;
    }
    internal static bool SupportsParenting => EngineHandle != 0 &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_entity_parent_2d", out _) &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_entities_set_parent_2d", out _);
    internal static bool SupportsStaticModels => EngineHandle != 0 &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_glb_validate", out _) &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_project_reimport_glb", out _);
    internal static bool SupportsModelAssemblies => EngineHandle != 0 &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_model_assembly", out _) &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_model_button_edit", out _);
    internal static bool SupportsModelFraming => EngineHandle != 0 &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_viewport_has_static_models", out _) &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_viewport_frame_static_models", out _);
    internal static bool SupportsViewportDimension => EngineHandle != 0 &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_viewport_dimension_get", out _) &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_viewport_dimension_set", out _);
    internal static bool SupportsPointerCapture => EngineHandle != 0 &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_viewport_captures_pointer", out _);
    internal static bool SupportsSceneDimensions => EngineHandle != 0 &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_scene_dimension_get", out _) &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_scene_dimension_set", out _) &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_project_create_with_dimension", out _) &&
        NativeLibrary.TryGetExport(EngineHandle, "pixie_project_destination_create_with_dimension", out _);

    public static void Use(string path)
    {
        if (LoadSucceeded)
            throw new InvalidOperationException("The editor hosts one game per process.");
        var sdk = Selection ?? throw new EngineException("Select an installed Engine SDK before loading a game.");

        var requested = System.IO.Path.GetFullPath(path);
        if (Path != null && !Path.Equals(requested, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new EngineException("Restart the editor to select another library after a failed load.");
        Path = requested;
        if (!ResolverInstalled)
        {
            NativeLibrary.SetDllImportResolver(typeof(PixieCapi).Assembly, Resolve);
            ResolverInstalled = true;
        }
        sdk.VerifyUnchanged();
        if (EngineHandle == 0)
        {
            PreferSystemRuntime(sdk);
            try { EngineHandle = NativeLibrary.Load(sdk.RuntimePath); }
            catch (Exception error) when (error is DllNotFoundException or BadImageFormatException)
            { throw new EngineException($"Cannot load the selected Engine SDK runtime: {error.Message}"); }
        }
        var runtimeVersion = ValidateNativeIdentity(sdk);
        SupportsFieldGroups = NativeLibrary.TryGetExport(EngineHandle, "pixie_field_group", out _);
        SupportsAuthoringTools = NativeLibrary.TryGetExport(EngineHandle, "pixie_field_authoring_lock", out _) &&
            NativeLibrary.TryGetExport(EngineHandle, "pixie_authoring_circle", out _);
        _ = NativeLibrary.TryGetExport(EngineHandle, "pixie_trigger_action_sources_v2", out var triggerActionSources);
        TriggerActionSources = triggerActionSources;
        if (NativeLibrary.TryGetExport(EngineHandle, "pixie_session_open_project_module", out var openModule))
            OpenProjectModule = Marshal.GetDelegateForFunctionPointer<OpenModuleProject>(openModule);
        if (!Path.Equals(sdk.RuntimePath, StringComparison.OrdinalIgnoreCase))
        {
            if ((sdk.CapabilityBits & 1) == 0) throw new EngineException("The selected SDK cannot load game modules.");
            var result = PixieCapi.ModuleLoad(Path);
            EngineSession.Check(result, "load the development game module");
        }
        LoadedSdkVersion = runtimeVersion;
        LoadSucceeded = true;
    }

    // A compatible newer module may require a newer installed CRT than the SDK's sealed payload.
    // Choose System32 before the SDK loads any private runtime DLLs. Already-loaded DLLs remain pinned.
    private static void PreferSystemRuntime(EngineSdk sdk)
    {
        if (!OperatingSystem.IsWindows() || sdk.Identity.GetProperty("moduleIdentityContract").GetInt32() < 2)
            return;
        string[] names = sdk.Configuration == "Debug"
            ? ["vcruntime140d.dll", "vcruntime140_1d.dll", "vcruntime140_threadsd.dll", "msvcp140d.dll",
                "msvcp140_1d.dll", "msvcp140_2d.dll", "msvcp140d_atomic_wait.dll", "msvcp140d_codecvt_ids.dll", "concrt140d.dll"]
            : ["vcruntime140.dll", "vcruntime140_1.dll", "vcruntime140_threads.dll", "msvcp140.dll",
                "msvcp140_1.dll", "msvcp140_2.dll", "msvcp140_atomic_wait.dll", "msvcp140_codecvt_ids.dll", "concrt140.dll"];
        foreach (var name in names)
        {
            if (GetModuleHandleW(name) != 0) continue;
            var path = System.IO.Path.Combine(Environment.SystemDirectory, name);
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
                SystemRuntimeHandles.Add(handle);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string moduleName);

    // Installed mode never discovers an Engine checkout or substitutes a module-adjacent runtime.
    public static string Find(string game)
    {
        if (File.Exists(game))
            return System.IO.Path.GetFullPath(game);
        if (game == SceneGame && Selection is { } sdk) return sdk.RuntimePath;
        throw new EngineException("Select an Engine SDK and supply an explicit game-module path.");
    }

    // The games built next to the loaded one: every "<name>-module" library in its directory, but the
    // engine's own library for projects, which is not a game.
    public static IReadOnlyList<string> Siblings()
    {
        var directory = System.IO.Path.GetDirectoryName(Loaded)!;
        var pattern = OperatingSystem.IsWindows() ? "*-module.dll" : "lib*-module.so";
        return Directory.GetFiles(directory, pattern)
            .Select(GameName)
            .Where(name => name != SceneGame)
            .Order()
            .ToList();
    }

    private static string GameName(string file)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(file);
        if (!OperatingSystem.IsWindows() && name.StartsWith("lib", StringComparison.Ordinal))
            name = name[3..];
        return name[..^"-module".Length];
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        return name == PixieCapi.Library ? EngineHandle : 0;
    }

    private static unsafe string ValidateNativeIdentity(EngineSdk sdk)
    {
        try
        {
            var length = PixieCapi.SdkIdentity(null, 0);
            if (length is <= 0 or > 65535) throw new EngineException("The selected runtime returned an invalid SDK identity size.");
            var bytes = new byte[length + 1];
            fixed (byte* buffer = bytes)
                if (PixieCapi.SdkIdentity(buffer, bytes.Length) != length || bytes[length] != 0 || Array.IndexOf(bytes, (byte)0) != length)
                    throw new EngineException("The selected runtime returned an inconsistent SDK identity.");
            _ = new UTF8Encoding(false, true).GetString(bytes, 0, length);
            using var document = EngineSdk.Parse(bytes[..length]);
            return sdk.ValidateRuntime(document.RootElement, PixieCapi.Capabilities());
        }
        catch (Exception error) when (error is EntryPointNotFoundException or System.Text.Json.JsonException or DecoderFallbackException
            or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new EngineException($"The selected runtime has no supported SDK identity: {error.Message}"); }
    }
}
