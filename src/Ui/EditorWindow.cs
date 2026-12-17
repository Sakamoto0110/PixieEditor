using System.Diagnostics;
using Hexa.NET.GLFW;
using Hexa.NET.ImGui;
using Hexa.NET.ImGui.Backends.GLFW;
using Hexa.NET.ImGui.Backends.OpenGL3;
using PixieEditor.Native;
// Hexa.NET.GLFW and the GLFW backend each have a window handle type, over the same GLFW window.
using BackendWindow = Hexa.NET.ImGui.Backends.GLFW.GLFWwindowPtr;
using GLFWmonitorPtr = Hexa.NET.GLFW.GLFWmonitorPtr;
using GLFWwindowPtr = Hexa.NET.GLFW.GLFWwindowPtr;

namespace PixieEditor.Ui;

// The editor's window: GLFW with an OpenGL 4.5 core context, which the engine shares, Dear ImGui with
// docking through its GLFW and OpenGL3 backends, and the four panels. Without a game or a project on
// the command line, it shows the start screen first. One game or project per window: P/Invoke binds
// one library per process, so another one opens in a new editor.
internal sealed class EditorWindow(EditorOptions options, string[] launchArguments)
{
    private static readonly string EditorTitle = $"Pixie Editor {typeof(EditorWindow).Assembly.GetName().Version?.ToString(3)}";

    // What closing the window, or opening another project, waits on when the scene is not saved.
    private enum Leaving { None, Close, OtherProject, Reopen }

    private const int ViewWidth = 800;
    private const int ViewHeight = 600;
    private const string UnsavedPopup = "Unsaved changes";

    private readonly EditorSettings Settings = EditorSettings.Load();
    private double Start;
#if PIXIE_DEVELOPMENT
    private bool CaptureFinished;
#endif
    // Whether the first project needs the default panel layout.
    private bool FirstLayout;
    private EngineSdk? SelectedSdk;
    private WindowsGlfw? GlfwProvider;

    public unsafe int Run()
    {
        if (options.After is { } pid)
            WaitForExit(pid);
        var savedSdkError = SelectInitialSdk();
        if (WindowsGlfw.Applies)
            GlfwProvider = new WindowsGlfw(SelectedSdk);

        var layoutPath = EditorSettings.LayoutPath;
#if PIXIE_DEVELOPMENT
        layoutPath = options.LayoutOverride ?? layoutPath;
#endif
        Directory.CreateDirectory(Path.GetDirectoryName(layoutPath)!);
        if (options.LegacyLayout is { } legacy && !File.Exists(layoutPath))
        {
            try { File.Copy(legacy, layoutPath, overwrite: false); }
            catch (IOException) when (File.Exists(layoutPath)) { }
        }
        FirstLayout = !EditorSettings.HasProjectLayout(layoutPath);

        if (GLFW.Init() == 0)
            throw new InvalidOperationException("GLFW could not start.");

        GLFW.WindowHint(GLFW.GLFW_CONTEXT_VERSION_MAJOR, 4);
        GLFW.WindowHint(GLFW.GLFW_CONTEXT_VERSION_MINOR, 5);
        GLFW.WindowHint(GLFW.GLFW_OPENGL_PROFILE, GLFW.GLFW_OPENGL_CORE_PROFILE);
        GLFW.WindowHint(GLFW.GLFW_OPENGL_FORWARD_COMPAT, GLFW.GLFW_TRUE);
#if PIXIE_DEVELOPMENT
        if (options.DevHidden || options.ReopenProbe != null) GLFW.WindowHint(GLFW.GLFW_VISIBLE, GLFW.GLFW_FALSE);
#endif

        var window = GLFW.CreateWindow(1600, 900, EditorTitle, default(GLFWmonitorPtr), default(GLFWwindowPtr));
        if (window.Handle == null)
        {
            GLFW.Terminate();
            throw new InvalidOperationException("GLFW could not open a window with an OpenGL 4.5 core context.");
        }

        WindowIcon.Apply(window);
        GLFW.MakeContextCurrent(window);
        GLFW.SwapInterval(1);
        Gl.Load();

        var context = ImGui.CreateContext();
        ImGui.SetCurrentContext(context);
        var io = ImGui.GetIO();
        var layoutStorage = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8(layoutPath);
        io.IniFilename = (byte*)layoutStorage;
        // No keyboard navigation: the arrows belong to the game while the viewport has focus.
        io.ConfigFlags |= ImGuiConfigFlags.DockingEnable;
        KeyEvents.Install(window);
        DropEvents.Install(window);
        ImGuiImplGLFW.SetCurrentContext(context);
        ImGuiImplGLFW.InitForOpenGL(new BackendWindow((Hexa.NET.ImGui.Backends.GLFW.GLFWwindow*)window.Handle), true);
        ImGuiImplOpenGL3.SetCurrentContext(context);
        ImGuiImplOpenGL3.Init("#version 450");

        Start = GLFW.GetTime();
        var exitCode = 0;
        try
        {
            GlfwProvider?.VerifyCurrentContext((nint)window.Handle);
            var session = Open(window, savedSdkError);
            if (session != null)
            {
                using (session)
                {
                    GlfwProvider?.VerifyCurrentContext((nint)window.Handle);
                    exitCode = Edit(window, session);
                }
            }
        }
        finally
        {
            ImGuiImplOpenGL3.Shutdown();
            ImGuiImplGLFW.Shutdown();
            // Each backend DLL keeps its own copy of the current context, which DestroyContext does not
            // clear; left pointing at the freed context, it faulted the process at exit about half the
            // time (the cause was found in PixieInspector: Sakamoto0110/PixieInspector#6).
            ImGuiImplOpenGL3.SetCurrentContext(default);
            ImGuiImplGLFW.SetCurrentContext(default);
            ImGui.DestroyContext(context);
            System.Runtime.InteropServices.Marshal.FreeCoTaskMem(layoutStorage);
            GLFW.DestroyWindow(window);
            GLFW.Terminate();
        }
        return exitCode;
    }

    private string? SelectInitialSdk()
    {
        var explicitSdk = EngineSdk.Override(options.SdkRoot, Environment.GetEnvironmentVariable("PIXIE_SDK_ROOT"));
        if (explicitSdk is { } requested)
            SelectSdk(EngineSdk.Load(requested.Root, options.SdkProfile ?? "authoring", options.NativeConfiguration ?? "Release",
                requested.Origin, options.SdkId, options.SdkBuildId, options.SdkManifestSha256));
        else if (options.SdkProfile == null && options.NativeConfiguration == null)
        {
            try
            {
                var projectSdk = options.ProjectAction == null && options.Project is { } folder
                    ? Settings.FindProjectSdk(folder)?.Load(folder) : null;
                if ((projectSdk ?? Settings.RecallSdk()) is { } saved) SelectSdk(saved);
            }
            catch (EngineException error)
            {
                return $"The saved Engine SDK could not be used. Choose an installed SDK. {error.Message}";
            }
        }
        return null;
    }

    // The session the command line asks for, or the one chosen on the start screen.
    private EngineSession? Open(GLFWwindowPtr window, string? savedSdkError)
    {
        if (options.Project is { } folder)
        {
            var choice = new ProjectChoice(folder, options.ProjectAction is "create" or "create-3d",
                options.ProjectAction == "adopt", options.ProjectAction == "create-3d" ? SceneDimension.ThreeD : SceneDimension.TwoD);
            if (options.RecoverProjectOpen && SelectedSdk != null)
            {
                try { return OpenChoice(window, choice); }
                catch (Exception error) when (IsProjectOpenError(error))
                {
                    Console.Error.WriteLine($"[error] {error.Message}");
                    return ChooseProject(window, savedSdkError: error.Message);
                }
            }
            return SelectedSdk != null ? OpenChoice(window, choice) : ChooseProject(window, choice, savedSdkError);
        }

        if (options.Game is { } game)
        {
            if (SelectedSdk == null && !ChooseSdk(window, savedSdkError)) return null;
            GameLibrary.Use(GameLibrary.Find(game));
            return EngineSession.Create(ViewWidth, ViewHeight, options.Seed);
        }

        return ChooseProject(window, savedSdkError: savedSdkError);
    }

    private void SelectSdk(EngineSdk sdk)
    {
        if (options.SdkId != null && options.SdkId != sdk.Id || options.SdkBuildId != null && options.SdkBuildId != sdk.BuildId ||
            options.SdkManifestSha256 != null && options.SdkManifestSha256 != sdk.ManifestSha256)
            throw new EngineException("Choose the exact Engine SDK expected by this Editor restart.");
#if PIXIE_DEVELOPMENT
        if (options.DevChannel != null && (sdk.CapabilityBits & 2) == 0)
            throw new EngineException("The selected SDK has no local automation capability. Choose the separate private distribution explicitly.");
#endif
        GameLibrary.SelectSdk(sdk); SelectedSdk = sdk;
    }

    private unsafe bool ChooseSdk(GLFWwindowPtr window, string? savedSdkError)
    {
        var screen = new StartScreen(Settings, profile: options.SdkProfile, configuration: options.NativeConfiguration,
            expectedId: options.SdkId, expectedBuildId: options.SdkBuildId, expectedManifestSha256: options.SdkManifestSha256);
        screen.RequestSdk();
        screen.Error = savedSdkError;
        while (GLFW.WindowShouldClose(window) == 0)
        {
            GLFW.PollEvents(); BeginFrame(); _ = screen.Draw(); KeyEvents.Pending.Clear(); EndFrame(window, GLFW.GetTime());
            if (screen.SelectedSdk is { } sdk)
            {
                SelectSdk(sdk);
                return !RestartForGlfw(sdk);
            }
        }
        return false;
    }

    private unsafe EngineSession? ChooseProject(GLFWwindowPtr window, ProjectChoice? pending = null, string? savedSdkError = null)
    {
        var screen = new StartScreen(Settings, SelectedSdk, options.SdkProfile, options.NativeConfiguration,
            options.SdkId, options.SdkBuildId, options.SdkManifestSha256);
        if (pending != null) screen.RequestProject(pending);
        screen.Error = savedSdkError;
        while (GLFW.WindowShouldClose(window) == 0)
        {
            GLFW.PollEvents();
            BeginFrame();
            var choice = screen.Draw();
            // Keys typed on the start screen are not for the game.
            KeyEvents.Pending.Clear();
            EndFrame(window, GLFW.GetTime());
            if (choice == null)
                continue;

            EngineSdk? sdk;
            try
            {
                sdk = screen.SdkFor(choice);
                if (sdk == null)
                {
                    screen.RequestProject(choice);
                    continue;
                }
            }
            catch (EngineException e)
            {
                if (screen.SelectedSdk?.Origin is "launch" or "environment") screen.Error = e.Message;
                else screen.ResolveProjectSdk(choice, e.Message);
                continue;
            }
            try
            {
                SelectSdk(sdk);
                return RestartForGlfw(sdk, choice, recoverProjectOpen: true) ? null : OpenChoice(window, choice);
            }
            catch (Exception e) when (IsProjectOpenError(e))
            {
                screen.Error = e.Message;
            }
        }

        return null;
    }

    private static bool IsProjectOpenError(Exception error) =>
        error is EngineException or IOException or UnauthorizedAccessException or DllNotFoundException or
            EntryPointNotFoundException or BadImageFormatException or System.ComponentModel.Win32Exception;

    private bool RestartForGlfw(EngineSdk sdk, ProjectChoice? choice = null, bool recoverProjectOpen = false)
    {
        if (GlfwProvider == null || GlfwProvider.Matches(sdk)) return false;
        var action = choice is { Create: true, Dimension: SceneDimension.ThreeD } ? "create-3d"
            : choice is { Create: true } ? "create" : choice is { AdoptSdk: true } ? "adopt" : null;
        Process.Start(EditorLaunch.WithGraphicsProvider(sdk, launchArguments, Environment.ProcessId, choice?.Folder, action, recoverProjectOpen));
        return true;
    }

    private EngineSession? OpenChoice(GLFWwindowPtr window, ProjectChoice choice)
    {
        if (choice.Create)
        {
            // Creating needs a library: the generic one, which a new project opens with.
            if (!GameLibrary.IsLoaded)
                GameLibrary.Use(GameLibrary.Find(GameLibrary.SceneGame));
            EngineSession.CreateProject(choice.Folder, choice.Dimension);
            SdkRequirements.Adopt(choice.Folder, SelectedSdk!);
            Console.Error.WriteLine($"[info] Created {choice.Folder}");
        }
        else if (choice.AdoptSdk && !SdkRequirements.Validate(choice.Folder, SelectedSdk!))
            SdkRequirements.Adopt(choice.Folder, SelectedSdk!);

        return OpenProject(window, choice.Folder);
    }

    // Opens a project: its code, if it has any, is built first on the build screen. Null when the
    // window was closed, or when another editor opens the project instead (below).
    private EngineSession? OpenProject(GLFWwindowPtr window, string folder)
    {
        var sdk = SelectedSdk ?? throw new EngineException("Choose an Engine SDK before opening a project.");
        _ = SdkRequirements.Validate(folder, sdk);
        var library = GameLibrary.Find(GameLibrary.SceneGame);
        if (ProjectBuild.HasCode(folder))
        {
            if (sdk.Generation != null)
            {
                var build = ProjectBuild.Prepare(folder, sdk);
                if (GameLibrary.IsLoaded)
                {
                    Relaunch(["--project", folder]);
                    return null;
                }
                var outcome = BuildProject(window, build);
                if (outcome == null) return null;
                if (outcome.Library != null) library = outcome.Library;
            }
            else
            {
                // Older SDKs can still open an existing module admitted by their native identity.
                var output = Path.Combine(folder, "bin", sdk.Configuration);
                var modules = Directory.Exists(output) ? Directory.GetFiles(output, "*-module.dll") : [];
                if (modules.Length != 1)
                    throw new EngineException("Build this project's game module with the selected Engine SDK before opening it.");
                library = modules[0];
            }
        }

        // P/Invoke binds one library per process: if another is bound already (the generic one, after
        // creating a project on the start screen), a new editor opens this project.
        if (GameLibrary.IsLoaded && !string.Equals(GameLibrary.Loaded, Path.GetFullPath(library), StringComparison.OrdinalIgnoreCase))
        {
            Relaunch(["--project", folder]);
            return null;
        }

        if (!GameLibrary.IsLoaded)
            GameLibrary.Use(library);
        var session = EngineSession.OpenProject(ViewWidth, ViewHeight, folder);
        if (options.Recent)
        {
            Settings.RememberProjectSdk(folder, sdk);
            Settings.Remember(folder);
        }
        Console.Error.WriteLine($"[info] Opened {folder} with {Path.GetFileName(library)}");
        return session;
    }

    // The build screen until the build succeeds, or the user opens the project without its code; null
    // when the window was closed.
    private unsafe BuildOutcome? BuildProject(GLFWwindowPtr window, ProjectBuild.BuildPlan plan)
    {
        using var screen = new BuildScreen(plan);
        screen.Start();
        while (GLFW.WindowShouldClose(window) == 0)
        {
            GLFW.PollEvents();
            BeginFrame();
            var outcome = screen.Draw();
            KeyEvents.Pending.Clear();
            EndFrame(window, GLFW.GetTime(), timed: false);
            if (outcome != null)
                return outcome;
        }

        return null;
    }

    // Waits for an earlier editor to exit, so the game library it held can be built again.
    private static void WaitForExit(int pid)
    {
        try
        {
            using var earlier = Process.GetProcessById(pid);
            if (!earlier.WaitForExit(TimeSpan.FromSeconds(15)))
                Console.Error.WriteLine($"[warning] The editor {pid} is still running; its game library may be in use.");
        }
        catch (ArgumentException)
        {
            // It has exited already.
        }
    }

    private unsafe int Edit(GLFWwindowPtr window, EngineSession session)
    {
        // The command line's times count from here, not from a build before.
        Start = GLFW.GetTime();
        var project = session.ProjectFolder != null;
        var firstLayout = FirstLayout;
        var gameName = options.Game is { } game ? Program.GameName(game) : GameLibrary.SceneGame;
        CodeReopen.State? resumed = null;
#if PIXIE_DEVELOPMENT
        string? resumeError = null;
#endif
        if (options.ResumeCode != null)
        {
            try { resumed = CodeReopen.Restore(session, options.ResumeCode); }
            catch (Exception error) when (error is EngineException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
            {
#if PIXIE_DEVELOPMENT
                resumeError = error.Message;
#endif
                Status.Show(error.Message, error: true);
            }
        }
        var selection = new Selection();
        if (resumed != null) selection.Set(resumed.Selection.Select(session.Find).OfType<uint>().ToArray(),
            resumed.Anchor is { } anchor ? session.Find(anchor) : null);
        if (resumed?.World == true) selection.SetWorld();
        if (resumed?.Scope is { } resumedScope)
        {
            if (session.SceneScopes().Any(s => s.Id == resumedScope)) selection.SetScope(resumedScope);
            else selection.SetWorld();
        }
        CodeReopen.Request? pendingCode = resumed?.Pending;
        var history = new Editing.History();
        history.SelectDestination(session.ActiveDestinationId);
        var authoring = new Authoring(session, selection, history);
        if (pendingCode != null)
        {
            try
            {
                var attach = CodeReopen.ResolveAttachment(session, pendingCode);
                authoring.AddComponent(attach.Entities, attach.Type);
                if (attach.Entities.Any(entity => !session.Has(entity, attach.Type)))
                    throw new EngineException("The rebuilt component was not added to every target. Inspect the error and rebuild again; the request is retained.");
                pendingCode = null;
            }
            catch (EngineException error) { Status.Show(error.Message, error: true); }
        }
        var recorder = new Editing.EditRecorder(session, history, () => authoring.Recording);
        var files = new AssetChooser(session.ProjectFolder);
        using var assets = new AssetManagerPanel(session, files, selection, authoring);
        using var codeBuild = new CodeBuildPanel();
        using var inspector = new InspectorPanel(session, authoring, recorder, files)
        {
            OpenAtlasFrame = assets.OpenFrame,
            CodeBuildPending = () => codeBuild.Pending
        };
        var viewport = new ViewportPanel(session, selection, authoring, files).Started();
        viewport.Recorder = recorder;
        session.Edits.GestureActive = () => recorder.HasPendingEdits || inspector.HasActiveAuthoringGesture ||
            viewport.HasActiveAuthoringGesture || ImGui.IsAnyItemActive();
        var sceneEditor = new Editing.SceneDocumentEditor(session, selection, history, recorder, () => false, () => inspector.Rebind(selection));
        authoring.SceneEditor = sceneEditor;
        authoring.Scenes = new Editing.SceneAuthoring(session, selection, history, sceneEditor)
        {
            DestinationSwitchBlocked = () => codeBuild.Pending,
            DestinationChanged = viewport.OnDestinationChanged
        };
        viewport.Mode = options.Mode ?? (project ? ViewportMode.Select : ViewportMode.Game);
        var entities = new EntitiesPanel(session, selection, authoring);
        var controls = new SessionPanel(session, gameName) { InspectWorld = selection.SetWorld };
        if (options.Select != null && entities.Find(options.Select) is { } chosen)
            selection.Set(chosen);
#if PIXIE_DEVELOPMENT
        if (options.ReopenProbe is { } probe && options.ResumeCode != null)
        {
            var folder = session.ProjectFolder!;
            var full = ProjectCode.CheckedPath(folder, Path.GetRelativePath(folder, Path.GetFullPath(probe)));
            var expected = ProjectCode.CheckedPath(folder, ".local/editor-reopen").TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(expected, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new EngineException("The reopen qualification probe must stay inside this project's .local/editor-reopen folder.");
            var snapshot = session.ProjectSnapshot();
            if (System.Text.Encoding.UTF8.GetByteCount(snapshot) > 1024 * 1024)
                throw new EngineException("The reopen qualification snapshot exceeds 1 MiB.");
            var result = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                Restored = resumed != null,
                Error = resumeError,
                Version = resumed?.Version ?? 0,
                Unsaved = session.Unsaved,
                Snapshot = snapshot,
                Selection = selection.Items.Select(session.SceneId).OfType<ulong>().ToArray(),
                Anchor = selection.Anchor is { } anchor ? session.SceneId(anchor) : null,
                Scope = selection.Scope,
                WorldTarget = selection.IsWorld,
                EnvironmentKind = (int)session.ViewportEnvironmentSelection.Kind,
                EnvironmentSceneId = session.ViewportEnvironmentSelection.SceneId,
                history.UndoCount,
                history.RedoCount,
                ProcessId = Environment.ProcessId,
                ParentProcessId = options.After
            });
            if (result.Length > 2 * 1024 * 1024)
                throw new EngineException("The reopen qualification result exceeds 2 MiB.");
            using var resultFile = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            resultFile.Write(result);
            resultFile.Flush(flushToDisk: true);
        }
#endif

        if (options.TimeScale is { } scale)
            session.TimeScale = scale;
        if (options.Paused)
            session.Paused = true;
#if PIXIE_DEVELOPMENT
        if (options.QuitAfterSteps is { } captureSteps)
        {
            if (session.Editing) viewport.StartPlaying();
            viewport.Capture = new Development.DeterministicCapture(session, captureSteps);
            controls = new SessionPanel(session, gameName) { Deterministic = true, InspectWorld = selection.SetWorld };
        }
#endif

        var leaving = Leaving.None;
        using var exportPanel = new ExportPanel(session, GameLibrary.Selection);
        Action<string>? startExport = null;
        bool Exporting() => exportPanel.Running;
#if PIXIE_DEVELOPMENT
        if (exportPanel.Available) startExport = exportPanel.Start;
        using var channel = options.DevChannel is { } channelName
            ? new Development.EditorChannel(channelName, options.DevCaptureDirectory ?? Path.Combine("build", "captures", channelName),
                session, selection, inspector, history, command =>
                {
                    var ran = RunCommand(command, session, authoring, selection, entities, viewport, inspector, sceneIds: true);
                    recorder.Close();
                    return ran;
                }) : null;
        viewport.AgentDriven = channel != null && !options.DevInteractive;
        if (channel != null)
        {
            viewport.AgentRenderFailure = channel.ReportRenderFailure;
            controls = new SessionPanel(session, gameName) { Deterministic = viewport.AgentDriven, InspectWorld = selection.SetWorld };
        }
#endif
        var askToSave = false;
        var confirmed = false;
        var reloadInPlace = GameLibrary.OpenProjectModule != null;
#if PIXIE_DEVELOPMENT
        // The process-reopen qualification option exercises the legacy restart path.
        if (options.ReopenProbe != null) reloadInPlace = false;
#endif
        void BuildCode(bool addCode = false)
        {
            if (!session.Editing) { Status.Show("Stop Play before adding or rebuilding project code.", error: true); return; }
            if (codeBuild.Pending) return;
            var folder = session.ProjectFolder!;
            var sdk = SelectedSdk!;
            try
            {
                if (addCode) ProjectBuild.AddCode(folder, sdk);
                var plan = ProjectBuild.Prepare(folder, sdk);
                if (reloadInPlace) codeBuild.Start(plan);
                else
                {
                    leaving = Leaving.Reopen;
                    confirmed = true;
                }
            }
            catch (EngineException error) { Status.Show(error.Message, error: true); }
        }

        void ApplyReload(string module)
        {
            recorder.Close();
            session.PrepareBindingsReplacement();
            var size = viewport.RenderSize;
            using var candidate = session.OpenReloadCandidate(size.Width, size.Height, module);
            var attachment = pendingCode is { } request ? CodeReopen.ResolveAttachment(candidate, request) : ((int Type, uint[] Entities)?)null;
#if PIXIE_DEVELOPMENT
            channel?.PrepareReload(candidate);
#endif
            candidate.Render();
            selection.PreserveThrough(session, () => session.PublishReload(candidate, module));
            history.Clear();
            viewport.OnCodeReload();
            if (attachment is { } attach)
            {
                authoring.AddComponent(attach.Entities, attach.Type);
                if (attach.Entities.Any(entity => !session.Has(entity, attach.Type)))
                    throw new EngineException("Project code was reloaded; the new component still needs to be attached.");
                pendingCode = null;
            }
        }

        var toolbar = new Toolbar(session, viewport, authoring, selection)
        {
            ShowAssets = assets.Open,
            Export = exportPanel.Available ? exportPanel.Open : null,
            Save = () => Save(session),
            AddCode = () => BuildCode(addCode: true),
            BuildAndReopen = () => BuildCode(),
            ReloadsCodeInPlace = reloadInPlace,
            CodeBuildPending = () => codeBuild.Pending,
            HasBuildOutput = () => codeBuild.HasOutput,
            ShowBuildOutput = codeBuild.Show,
            OtherProject = () =>
            {
                if (project && session.Unsaved)
                {
                    leaving = Leaving.OtherProject;
                    askToSave = true;
                }
                else
                {
                    OpenStartScreen(session.ProjectFolder);
                    confirmed = true;
                    GLFW.SetWindowShouldClose(window, GLFW.GLFW_TRUE);
                }
            },
        };

        var sessionTitle = $"{EditorTitle} - SDK {GameLibrary.LoadedSdkVersion}";
        var title = "";
        var exitCode = 0;
        var previous = GLFW.GetTime();
        viewport.DrawControls = toolbar.DrawViewportControls;
        var editsApplied = false;
        var nextCommand = 0;
        var commandResumeAt = 0.0;
        var savedOnce = false;
        void ClosePrompt()
        {
            if (askToSave)
            {
                ImGui.OpenPopup(UnsavedPopup);
                askToSave = false;
            }
            if (DrawUnsavedPrompt(session) is not { } leave) return;
            if (leave)
            {
                if (leaving == Leaving.OtherProject) OpenStartScreen(session.ProjectFolder);
                confirmed = true;
                GLFW.SetWindowShouldClose(window, GLFW.GLFW_TRUE);
            }
            if (leaving != Leaving.Reopen || !leave) leaving = Leaving.None;
        }
        void FinishRecoveryFrame(double now)
        {
            if (session.Edits.IsBlocked) CandidateRecoveryPanel.Draw(session);
            ClosePrompt();
            var recoveryExporting = Exporting();
            if (TimedQuit(now) && !recoveryExporting) confirmed = true;
            KeyEvents.Pending.Clear();
            EndFrame(window, now, timed: !recoveryExporting);
        }
        while (!controls.CloseRequested)
        {
            if (GLFW.WindowShouldClose(window) != 0)
            {
                if (confirmed || !project || !session.Unsaved)
                    break;
                // The scene has changes: ask first.
                GLFW.SetWindowShouldClose(window, GLFW.GLFW_FALSE);
                leaving = Leaving.Close;
                askToSave = true;
            }

            GLFW.PollEvents();
            var now = GLFW.GetTime();
            var frameDelta = now - previous;
            previous = now;
            BeginFrame();

            if (session.Edits.IsBlocked)
            {
#if PIXIE_DEVELOPMENT
                channel?.Drain(); // Read-only World queries and explicit recovery remain available.
#endif
                FinishRecoveryFrame(now);
                continue;
            }

            viewport.CloseColliderGestureBeforeCommands();
            authoring.Scenes.ProcessPending();
            if (session.Edits.IsBlocked) { FinishRecoveryFrame(now); continue; }
            codeBuild.ApplyIfReady(session.Editing && leaving == Leaving.None && !Exporting() &&
                session.Edits.GestureActive?.Invoke() != true, ApplyReload);
            if (session.Edits.IsBlocked) { FinishRecoveryFrame(now); continue; }
            if (inspector.RebuildRequested)
            {
                inspector.RebuildRequested = false;
                session.Reset();
            }

            var io = ImGui.GetIO();
            if (project && io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.S, false))
                Save(session);
            // The editing shortcuts, unless a text field has the keyboard.
            if (!io.WantTextInput)
            {
                if (io.KeyCtrl && !io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.Z, false))
                    authoring.Undo();
                if (session.Edits.IsBlocked) { FinishRecoveryFrame(now); continue; }
                if (io.KeyCtrl && (ImGui.IsKeyPressed(ImGuiKey.Y, false) || (io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.Z, false))))
                    authoring.Redo();
                if (session.Edits.IsBlocked) { FinishRecoveryFrame(now); continue; }
                if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.D, false))
                    authoring.Duplicate([.. selection.Items]);
                if (ImGui.IsKeyPressed(ImGuiKey.Delete, false))
                    authoring.Delete([.. selection.Items]);
            }

            // A rebuild, a deletion in the viewport, play, stop, or the game itself may have taken
            // entities away.
            selection.Prune(session);

            var dockspace = ImGui.GetID("dockspace");
            if (firstLayout)
            {
                DockDefaultLayout(dockspace);
                firstLayout = false;
            }

#if PIXIE_DEVELOPMENT
            if (channel != null)
            {
                // An interactive viewport advances after processing its local input in Draw.
                if (viewport.AgentDriven) viewport.AdvancePlayback(frameDelta);
                channel.Drain();
                if (session.Edits.IsBlocked) { FinishRecoveryFrame(now); continue; }
            }
#endif
            toolbar.Draw();
            if (session.Edits.IsBlocked) { FinishRecoveryFrame(now); continue; }
            ImGui.DockSpaceOverViewport(dockspace);
            // Advance before drawing the live destination and binding its inspector for this frame.
            var drawLiveViewportFirst = !session.Editing && session.DestinationCount > 1;
            if (drawLiveViewportFirst) viewport.Draw(frameDelta, window);
            controls.Draw();
            entities.Draw();
            inspector.Draw(selection);
            if (inspector.TakeCreatedCodeComponent() is { } created)
            {
                pendingCode = created with { Destination = session.ActiveDestinationId };
                BuildCode();
            }
            if (inspector.TriggerActionBuildRequested)
            {
                inspector.TriggerActionBuildRequested = false;
                BuildCode();
            }
            if (!drawLiveViewportFirst) viewport.Draw(frameDelta, window);
            assets.Draw();
#if PIXIE_DEVELOPMENT
            CaptureFinished = viewport.Capture?.Finished ?? false;
#endif
            files.Draw();
            codeBuild.Draw(session.Editing);
            exportPanel.Draw();
            if (exportPanel.Failed) exitCode = 3;

            ClosePrompt();

            // SDKs without project module reload rebuild in a new process.
            if (leaving == Leaving.Reopen && confirmed)
            {
                try
                {
                    var handoff = CodeReopen.Capture(session, selection.Items, pendingCode, selection.Anchor, selection.IsWorld, selection.Scope);
                    var arguments = new List<string> { "--project", session.ProjectFolder!, "--resume-code", handoff, "--mode", viewport.Mode.ToString() };
#if PIXIE_DEVELOPMENT
                    if (options.ReopenProbe is { } childProbe)
                        arguments.AddRange(["--reopen-probe", childProbe, "--quit-after", "2", "--recent", "off"]);
#endif
                    Relaunch([.. arguments]);
                    GLFW.SetWindowShouldClose(window, GLFW.GLFW_TRUE);
                }
                catch (Exception error) when (error is EngineException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                { Status.Show(error.Message, error: true); confirmed = false; }
                leaving = Leaving.None;
            }

            // The command line's edits go through the inspectors, once they exist; then its commands,
            // one per frame.
            if (!editsApplied && now - Start >= options.EditAfter)
            {
                exitCode = ApplyEdits(inspector) ? exitCode : 3;
                editsApplied = true;
            }
            else if (editsApplied && nextCommand < options.Commands.Count && now >= commandResumeAt)
            {
                var command = options.Commands[nextCommand++];
                if (command.StartsWith("wait=", StringComparison.Ordinal)
                    && double.TryParse(command[5..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
                    && double.IsFinite(seconds) && seconds >= 0 && seconds <= 3600)
                    commandResumeAt = now + seconds;
#if PIXIE_DEVELOPMENT
                else if (command == "buildreopen" && options.ReopenProbe != null)
                    toolbar.BuildAndReopen();
#endif
                else
                    exitCode = RunCommand(command, session, authoring, selection, entities, viewport, inspector, startExport) ? exitCode : 3;
            }

            if (session.Edits.IsBlocked) { FinishRecoveryFrame(now); continue; }
            // An inspector edit is one step, from the first write until no control is held.
            if (!ImGui.IsAnyItemActive()
#if PIXIE_INSPECTOR_FIELD_INTERACTIONS
                && !inspector.IsInteracting
#endif
            )
                recorder.Close();

            if (project && options.SaveAfter is { } saveAfter && !savedOnce && now - Start >= saveAfter)
            {
                Save(session);
                savedOnce = true;
            }

            var name = project ? session.ProjectName : gameName;
            var current = $"{sessionTitle} - {name}{(project && session.Unsaved ? " *" : "")}{(project && !session.Editing ? " - playing" : "")}";
            if (current != title)
            {
                GLFW.SetWindowTitle(window, current);
                title = current;
            }

            var exportInProgress = Exporting();
            if (!exportInProgress && exportPanel.Failed) exitCode = 3;
            var timedQuit = TimedQuit(now);
            if (timedQuit && !exportInProgress)
            {
                var stats = session.Stats;
                Console.Error.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"[info] Simulated {stats.Elapsed:F3} s in {stats.Steps} steps over {now - Start:F3} s of wall time, at {stats.TimeScale:0.##}x"));
                confirmed = true;
            }

            EndFrame(window, now, timed: !exportInProgress
#if PIXIE_DEVELOPMENT
                , afterRender: channel == null ? null : (width, height) => channel.AfterFrame(width, height, viewport.ChannelVisible)
#endif
            );
        }

        return exitCode;
    }

    private static void Save(EngineSession session)
    {
        try
        {
            session.Save();
            Status.Show($"Saved {session.ProjectName}");
        }
        catch (EngineException e)
        {
            Status.Show(e.Message, error: true);
        }
    }

    // A new editor at the start screen; this one closes.
    private void OpenStartScreen(string? folder)
    {
        var sdk = SelectedSdk;
        var useDefault = sdk?.Origin == "project-settings" || sdk != null &&
            (sdk.ManifestSha256 == Settings.SdkManifestSha256 ||
             folder != null && Settings.FindProjectSdk(folder)?.ManifestSha256 == sdk.ManifestSha256);
        Relaunch([], useDefault);
    }

    // A new editor with these options, which waits for this one to exit; this one closes.
    private void Relaunch(string[] arguments, bool useDefaultSdk = false)
    {
        if (!options.Recent)
            arguments = [.. arguments, "--recent", "off"];
#if PIXIE_DEVELOPMENT
        if (options.LayoutOverride is { } layout)
            arguments = [.. arguments, "--layout", layout];
#endif
        var sdk = SelectedSdk ?? throw new EngineException("No selected SDK is available for this restart.");
        Process.Start(EditorLaunch.Create(useDefaultSdk ? null : sdk, arguments, Environment.ProcessId));
    }

    // Asks what to do with unsaved changes; true to go on leaving, false to stay, null while open.
    private static bool? DrawUnsavedPrompt(EngineSession session)
    {
        bool? answer = null;
        if (!ImGui.BeginPopupModal(UnsavedPopup, ImGuiWindowFlags.AlwaysAutoResize))
            return null;

        ImGui.TextUnformatted($"{session.ProjectName} has changes that are not saved.");
        if (session.Edits.IsBlocked) ImGui.TextUnformatted("Recover the Inspector before saving, or discard changes to close.");
        ImGui.Spacing();
        ImGui.BeginDisabled(session.Edits.IsBlocked);
        if (ImGui.Button("Save", new System.Numerics.Vector2(120, 0)))
        {
            Save(session);
            answer = !session.Unsaved;
            if (answer == false)
                answer = null;
        }
        ImGui.EndDisabled();

        ImGui.SameLine();
        if (ImGui.Button("Don't save", new System.Numerics.Vector2(120, 0)))
            answer = true;
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new System.Numerics.Vector2(120, 0)) || ImGui.IsKeyPressed(ImGuiKey.Escape))
            answer = false;
        if (answer != null)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
        return answer;
    }

    private static void BeginFrame()
    {
        ImGuiImplOpenGL3.NewFrame();
        ImGuiImplGLFW.NewFrame();
        ImGui.NewFrame();
    }

    private bool TimedQuit(double now)
    {
#if PIXIE_DEVELOPMENT
        if (options.QuitAfterSteps.HasValue) return CaptureFinished;
#endif
        return options.QuitAfter > 0 && now - Start >= options.QuitAfter;
    }

    // Draws the frame; with --quit-after, saves the screenshot and closes once the time is up, except
    // while a project's code builds (`timed` false): the times count from when the project opens.
    private unsafe void EndFrame(GLFWwindowPtr window, double now, bool timed = true
#if PIXIE_DEVELOPMENT
        , Action<int, int>? afterRender = null
#endif
    )
    {
        ImGui.Render();
        ImGuiImplOpenGL3.RenderDrawData(ImGui.GetDrawData());
#if PIXIE_DEVELOPMENT
        if (afterRender != null)
        {
            int frameWidth, frameHeight;
            GLFW.GetFramebufferSize(window, &frameWidth, &frameHeight);
            afterRender(frameWidth, frameHeight);
        }
#endif

        var quitting = timed && TimedQuit(now);
        if (quitting && options.Screenshot != null)
        {
            int width, height;
            GLFW.GetFramebufferSize(window, &width, &height);
            Screenshot.Save(options.Screenshot, width, height);
            Console.Error.WriteLine($"[info] Screenshot: {options.Screenshot} ({width}x{height})");
        }

        GLFW.SwapBuffers(window);
        if (quitting)
            GLFW.SetWindowShouldClose(window, GLFW.GLFW_TRUE);
    }

    // One command of --do, as the editor's own gestures would run it; the state is logged after it.
    private static bool RunCommand(string command, EngineSession session, Authoring authoring, Selection selection,
        EntitiesPanel entities, ViewportPanel viewport, InspectorPanel inspector, Action<string>? export = null
#if PIXIE_DEVELOPMENT
        , bool sceneIds = false
#endif
    )
    {
        session.Edits.RequireMutation();
        var equals = command.IndexOf('=');
        var verb = equals < 0 ? command : command[..equals].TrimEnd('+');
        var adding = equals > 0 && command[equals - 1] == '+';
        var argument = equals < 0 ? "" : command[(equals + 1)..];
        var chosen = selection.Items.ToArray();
        var ok = true;
        switch (verb)
        {
            case "scenecreate": case "sceneselect": case "scenerename": case "sceneremove": case "scenemove": case "sceneconvert":
            case "worldpresentation": case "scenepresentation": case "presentationmigrate":
                try { ok = authoring.Scenes?.Run(verb, argument) == true; }
                catch (EngineException error)
                {
#if PIXIE_DEVELOPMENT
                    if (sceneIds) throw; // The channel preserves the structured failure receipt.
#endif
                    Status.Show(error.Message, error: true); ok = false;
                }
                break;
#if PIXIE_DEVELOPMENT
            case "export":
                if (export == null || session.ProjectFolder == null || !session.Editing || session.Unsaved || string.IsNullOrWhiteSpace(argument))
                    ok = false;
                else export(argument);
                break;
#endif
            case "create":
                ok = authoring.CreateEntity() != null;
                break;
            case "collider":
                ok = authoring.CreateMovementEntity(false) != null;
                break;
            case "character":
                ok = authoring.CreateMovementEntity(true) != null;
                break;
            case "compound":
                ok = authoring.MakeCompound(chosen);
                break;
            case "addshape":
            case "removeshape":
                if (chosen.Length == 1 && session.TypeIndex("CompoundCollider2D") is var compoundType and >= 0 && session.Has(chosen[0], compoundType))
                {
                    var list = session.FieldIndex(compoundType, "shapes");
                    var index = verb == "addshape" ? session.RecordInfo(chosen[0], compoundType, list).Count : int.Parse(argument, System.Globalization.CultureInfo.InvariantCulture);
                    authoring.EditRecord(chosen[0], compoundType, list, index, remove: verb == "removeshape");
                }
                else ok = false;
                break;
            case "shape":
                var shapeParts = argument.Split(':', 3);
                ok = shapeParts.Length == 3 && int.TryParse(shapeParts[0], out var shapeIndex) && inspector.SetShape(shapeIndex, shapeParts[1], shapeParts[2]);
                break;
            case "lightlayername":
                var lightNameParts = argument.Split(':', 2);
                ok = lightNameParts.Length == 2 && int.TryParse(lightNameParts[0], out var lightSlot)
                    && inspector.RenameLayer(LayerScheme.Light, lightSlot, lightNameParts[1]);
                break;
            case "lightdrag" when chosen.Length == 1 && argument.Split(':') is [var lightHandle, var lightTarget]
                && lightTarget.Split(',') is [var lightX, var lightY]
                && double.TryParse(lightX, System.Globalization.CultureInfo.InvariantCulture, out var lightWorldX)
                && double.TryParse(lightY, System.Globalization.CultureInfo.InvariantCulture, out var lightWorldY):
                var cancelLight = lightHandle.StartsWith("cancel", StringComparison.Ordinal);
                ok = viewport.DragLight(cancelLight ? lightHandle["cancel".Length..] : lightHandle, lightWorldX, lightWorldY, cancelLight);
                break;
            case "layername":
                var nameParts = argument.Split(':', 2);
                ok = nameParts.Length == 2 && int.TryParse(nameParts[0], out var layerSlot) && inspector.RenameLayer(layerSlot, nameParts[1]);
                break;
            case "layer":
                var layerParts = argument.Split(':', 3);
                ok = layerParts.Length == 3 && int.TryParse(layerParts[1], out var slot) && bool.TryParse(layerParts[2], out var enabled)
                    && inspector.SetLayer("Collider2D", layerParts[0], slot, enabled);
                break;
            case "shapelayer":
                var shapeLayerParts = argument.Split(':', 4);
                ok = shapeLayerParts.Length == 4 && int.TryParse(shapeLayerParts[0], out var itemIndex)
                    && int.TryParse(shapeLayerParts[2], out var itemSlot) && bool.TryParse(shapeLayerParts[3], out var itemEnabled)
                    && inspector.SetLayer("Collider2D", shapeLayerParts[1], itemSlot, itemEnabled, itemIndex);
                break;
            case "dynamic":
            case "compoundbox":
            case "kinematic":
            case "sensor":
            case "world":
                var preset = verb switch
                {
                    "dynamic" => PhysicsPreset.Dynamic, "compoundbox" => PhysicsPreset.Compound, "kinematic" => PhysicsPreset.Kinematic,
                    "sensor" => PhysicsPreset.Sensor, _ => PhysicsPreset.World
                };
                ok = authoring.CreatePhysicsEntity(preset) != null;
                break;
            case "duplicate":
                if (!authoring.Duplicate(chosen)) return false;
                break;
            case "delete":
                authoring.Delete(chosen);
                break;
            case "undo":
                authoring.Undo();
                break;
            case "redo":
                authoring.Redo();
                break;
#if PIXIE_DEVELOPMENT
            case "select" when (sceneIds ? FindSceneEntity(session, argument) : entities.Find(argument)) is { } found:
#else
            case "select" when entities.Find(argument) is { } found:
#endif
                if (adding)
                    selection.Add([found]);
                else
                    selection.Set(found);
                break;
            case "add" when chosen.Length > 0 && session.TypeIndex(argument) is var added and >= 0:
                authoring.AddComponent(chosen, added);
                break;
            case "font" when chosen.Length > 0 && session.TypeIndex("Text") is var textType and >= 0
                              && chosen.All(e => session.Has(e, textType)):
                if (authoring.ImportAsset(argument, "ttf") is { } fontPath)
                    authoring.SetText(chosen, textType, session.FieldIndex(textType, "font"), fontPath);
                else
                    ok = false;
                break;
            case "remove" when chosen.Length > 0 && session.TypeIndex(argument) is var removed and >= 0:
                authoring.Change(chosen, $"removal of {argument}", e => session.RemoveComponent(e, removed));
                break;
            case "save":
                session.Save();
                break;
            case "rename" when chosen.Length == 1:
                authoring.Rename(chosen[0], argument);
                break;
            case "drop" when argument.Split('@') is [var files, var point] && point.Split(',') is [var px, var py]
                              && double.TryParse(px, System.Globalization.CultureInfo.InvariantCulture, out var vx)
                              && double.TryParse(py, System.Globalization.CultureInfo.InvariantCulture, out var vy):
                ok = viewport.Drop(files.Split(';'), new System.Numerics.Vector2((float)vx, (float)vy)).Length > 0;
                break;
            case "image" when chosen.Length > 0 && session.TypeIndex("Sprite") is var spriteType and >= 0
                               && chosen.All(e => session.Has(e, spriteType)):
                if (authoring.ImportAsset(argument, "png") is { } imagePath)
                    authoring.SetDirectSpriteImage(chosen, spriteType, session.FieldIndex(spriteType, "image"), imagePath);
                else
                    ok = false;
                break;
            case "addpoint" when chosen.Length > 0 && FieldOf(session, argument) is { } list:
                authoring.AddPoint(chosen, list.Type, list.Field);
                break;
            case "removepoint" when chosen.Length > 0 && argument.Split('@') is [var listName, var indexText]
                                     && FieldOf(session, listName) is { } named
                                     && int.TryParse(indexText, System.Globalization.CultureInfo.InvariantCulture, out var pointIndex):
                authoring.RemovePoint(chosen, named.Type, named.Field, pointIndex);
                break;
            case "move" when chosen.Length > 0 && argument.Split(',') is [var x, var y]
                             && double.TryParse(x, System.Globalization.CultureInfo.InvariantCulture, out var dx)
                             && double.TryParse(y, System.Globalization.CultureInfo.InvariantCulture, out var dy):
                if (authoring.BeginMove(chosen, chosen[0]) is { } move)
                {
                    move.By(dx, dy);
                    authoring.EndMove(move);
                }
                break;
            case "colliderhandles":
                viewport.ColliderTools = true;
                break;
            case "physicsdebug" when uint.TryParse(argument, out var debugFlags) && debugFlags <= 127:
                session.PhysicsDebug = debugFlags;
                break;
            case "lightingdebug" when uint.TryParse(argument, out var lightingFlags) && lightingFlags <= 15:
                session.LightingDebug = lightingFlags;
                break;
            case "colliderdrag" when chosen.Length == 1 && argument.Split(':') is [var shapeText, var operation, var target]
                && int.TryParse(shapeText, out var colliderShapeIndex) && target.Split(',') is [var targetX, var targetY]
                && double.TryParse(targetX, System.Globalization.CultureInfo.InvariantCulture, out var worldX)
                && double.TryParse(targetY, System.Globalization.CultureInfo.InvariantCulture, out var worldY)
                && operation is "resize" or "rotate" or "height" or "cancel" or "cancelheight":
                viewport.ColliderTools = true;
                viewport.ColliderShape = Math.Max(0, colliderShapeIndex);
                if (authoring.BeginColliderDrag(chosen[0], colliderShapeIndex,
                    operation == "rotate" ? 1 : operation is "height" or "cancelheight" ? 2 : 0) is { } colliderGesture)
                {
                    authoring.UpdateColliderDrag(colliderGesture, worldX, worldY, snap: false);
                    authoring.EndColliderDrag(colliderGesture, cancel: operation is "cancel" or "cancelheight");
                }
                break;
            case "play":
                viewport.StartPlaying();
                break;
            case "stop":
                viewport.StopPlaying();
                break;
            default:
                ok = false;
                break;
        }

        selection.Prune(session);
        Console.Error.WriteLine($"[{(ok ? "info" : "error")}] After {command}: {Describe(session, authoring, selection)}");
        return ok;
    }

#if PIXIE_DEVELOPMENT
    private static uint? FindSceneEntity(EngineSession session, string text) => text.Length == 16 &&
        ulong.TryParse(text, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var id)
        ? session.Find(id) : null;
#endif

    // "Type.field" as a type and a field index; null when either is unknown.
    private static (int Type, int Field)? FieldOf(EngineSession session, string name)
    {
        var dot = name.IndexOf('.');
        if (dot < 0 || session.TypeIndex(name[..dot]) is not (var type and >= 0))
            return null;
        try
        {
            return (type, session.FieldIndex(type, name[(dot + 1)..]));
        }
        catch (EngineException)
        {
            return null;
        }
    }

    // Entities, the selection with names, positions, images, texts, and path points, and what undo and
    // redo would do.
    private static string Describe(EngineSession session, Authoring authoring, Selection selection)
    {
        var transform = session.TypeIndex("Transform2D");
        var sprite = session.TypeIndex("Sprite");
        var path = session.TypeIndex("Path");
        var text = session.TypeIndex("Text");
        var chosen = selection.Items.Select(e =>
        {
            var name = authoring.Describe(e);
            if (text >= 0 && session.Has(e, text))
                name += $" \"{session.GetText(e, text, session.FieldIndex(text, "text"))}\" ({session.GetText(e, text, session.FieldIndex(text, "font"))})";
            if (sprite >= 0 && session.Has(e, sprite))
                name += $" [{session.GetText(e, sprite, session.FieldIndex(sprite, "image"))}]";
            if (path >= 0 && session.Has(e, path))
                name += " <" + string.Join("; ", session.GetPoints(e, path, session.FieldIndex(path, "points"))
                    .Select(p => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{p.X:0.##},{p.Y:0.##}"))) + ">";
            if (transform < 0 || !session.Has(e, transform))
                return name;
            var at = session.Get(e, transform, session.FieldIndex(transform, "position"));
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{name} ({at.X:0.##}, {at.Y:0.##})");
        });
        return $"{session.Stats.Entities} entities; selected: [{string.Join(", ", chosen)}]; undo: {authoring.History.UndoName ?? "-"}; redo: {authoring.History.RedoName ?? "-"}; unsaved: {(session.Unsaved ? "yes" : "no")}";
    }

    private bool ApplyEdits(InspectorPanel inspector)
    {
        var ok = true;
        foreach (var (type, property, value) in options.Edits)
        {
            try
            {
                if (inspector.Set(type, property, value))
                {
                    Console.Error.WriteLine($"[info] Set {type}.{property} = {value} through the inspector");
                    continue;
                }

                Console.Error.WriteLine($"[error] The selected entity has no {type}.{property} to set");
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[error] Setting {type}.{property}: {e.Message}");
            }

            ok = false;
        }

        return ok;
    }

    // Session above Entities on the left, the Inspector on the right, the Viewport in the middle.
    private static unsafe void DockDefaultLayout(uint dockspace)
    {
        ImGuiP.DockBuilderRemoveNode(dockspace);
        ImGuiP.DockBuilderAddNode(dockspace, (ImGuiDockNodeFlags)ImGuiDockNodeFlagsPrivate.Space);
        ImGuiP.DockBuilderSetNodeSize(dockspace, ImGui.GetMainViewport().Size);

        uint left, rest, right, middle, top, bottom;
        ImGuiP.DockBuilderSplitNode(dockspace, ImGuiDir.Left, 0.2f, &left, &rest);
        ImGuiP.DockBuilderSplitNode(rest, ImGuiDir.Right, 0.3f, &right, &middle);
        ImGuiP.DockBuilderSplitNode(left, ImGuiDir.Up, 0.38f, &top, &bottom);
        ImGuiP.DockBuilderDockWindow("Session", top);
        ImGuiP.DockBuilderDockWindow("Entities", bottom);
        ImGuiP.DockBuilderDockWindow("Inspector", right);
        ImGuiP.DockBuilderDockWindow("Viewport", middle);
        ImGuiP.DockBuilderFinish(dockspace);
    }
}
