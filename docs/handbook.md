# First game: Editor walkthrough

Use a compatible public Editor, a complete installed SDK and a separate writable
game folder. Start with the [Engine setup guide](https://github.com/Sakamoto0110/PixieEngine/blob/ac48e01ed040ee607662e6cdf1f4ff9742c4b0f4/docs/handbook/setup.md#obtain-the-inputs)
for prerequisites and SDK selection. The published Engine handbook also
provides the C++ examples used below. Use documentation that matches the
artifacts supplied for your game.

## Required workflow for the Claude handoff

Use the optional [Engine assistant handoff](../../PixieEngine/docs/handbook/assistant-handoff.md#computer-use-workflow)
when the game owner requests a Computer Use walkthrough. Ask for the matching
guide from the artifact maintainer if you have a standalone Editor copy.
The [published predecessor](https://github.com/Sakamoto0110/PixieEngine/blob/ac48e01ed040ee607662e6cdf1f4ff9742c4b0f4/docs/handbook/README.md#handoff-instruction-for-an-assistant)
also describes the assistant-led workflow. For hands-on use, start below.

## 1. Choose the SDK and create a project

1. For Windows x64 **0.4.0.0**, download
   `PixieEditor-0.4.0.0-windows-x64.zip` from the
   [Editor release](https://github.com/Sakamoto0110/PixieEditor/releases/tag/v0.4.0.0)
   and `PixieEngine-SDK-0.4.0.0-windows-x64.zip` from the
   [Engine release](https://github.com/Sakamoto0110/PixieEngine/releases/tag/v0.4.0.0).
   Extract each complete ZIP into its own directory. The SDK ZIP contains
   `sdk.json` at its archive root, beside `include/`, `profiles/` and `cmake/`;
   this extracted directory is the SDK root to choose below. The separate
   `PixieEngine-Runtime-0.4.0.0-windows-x64.zip` supplies a player and DLLs for
   saved no-code projects, has no `sdk.json`, and cannot serve as an authoring SDK.
   Verify archives with each release's `SHA256SUMS.txt`, satisfy the
   [setup prerequisites](https://github.com/Sakamoto0110/PixieEngine/blob/ac48e01ed040ee607662e6cdf1f4ff9742c4b0f4/docs/handbook/setup.md#prerequisites-by-activity),
   then launch `PixieEditor.exe` from the extracted application directory.
   Keep its dependencies beside it.
2. On the start screen, inspect the SDK summary. Click **Choose SDK...** if needed.
3. Navigate to the installed SDK root containing `sdk.json`. In the folder
   picker, click the address/path field, replace its text with the supplied root,
   press Enter and click **Use SDK**. Expect the version, authoring profile and
   native configuration in the summary. It is normal for installation paths to
   be machine-specific; do not write them into portable game files.
   If another tool can see the folder and the Editor cannot, follow
   [cross-application path checks](https://github.com/Sakamoto0110/PixieEngine/blob/ac48e01ed040ee607662e6cdf1f4ff9742c4b0f4/docs/handbook/setup.md#when-a-path-works-in-one-application-but-not-another).
4. Click **New project**. Choose the parent directory in **Location**, and enter
   a distinct **Name** such as `HandbookPractice`. The resulting location/name
   directory must be new or empty. Click **Create**.
5. Expect the scene to open in **Editing**, with a starter blue circle named
   `shape`. The Session panel reports the project, Saved state and runtime.

For an existing game use **Open project** or its recent entry. Select the folder
containing its `.pixie` manifest. The current project is not overwritten
by choosing New. Prompts about unsaved changes have Save, Don't save and Cancel;
make that choice deliberately. See [projects](projects.md) for detailed routing.

## 2. Edit, undo, redo and save

1. Click `shape` in **Entities** or click the visible shape in the viewport.
2. In **Inspector > Transform2D**, click **position x**, enter `100`, and press
   Enter. Expect the object to move right and the title to acquire `*`.
3. Press **Ctrl+Z**. Expect x to return to its previous value. Press **Ctrl+Y**
   and expect the new value again. Finish text entry first; a focused text edit
   can have its own key handling.
4. In **Shape > kind**, choose **Triangle** so later rotation is visible.
5. Press **Ctrl+S**. Expect the `*` to disappear and Session to report Saved.

Position and size use world units; +Y points down. The Inspector displays
rotation in degrees although C++ uses radians. Shape size is half width/height.
Numeric fields can be typed; do not depend on viewport dragging for precision.
**+ Create** creates scene entities/presets. **Add component** attaches a type to
the selected entity; it is not another entity. An `x` on a component header
removes that component. Do not remove data just to dismiss a panel.

The padlock/chain icons are field interaction modes, not game mechanics. See
[field interactions](editor-field-interactions.md) before relying on their
selection/history behavior. Keep the ordinary v1 format for the C++ Behaviour
tutorial; **Convert to v2** is a separate explicit migration, not a required
setup step.

A consumer reported stale Inspector text after Undo of a custom field even
though the game value reverted. If encountered, finish the edit, reselect and
recapture, and compare the scene/game state and Edit menu history before making
another edit. This is a reported observation, not a defect reproduced by this
guide's author.

## 3. Add code and run a small behavior

1. Choose **Code > Add code**. It generates a CMake project, Project class,
   component registry and Spinner example, then rebuilds and reopens.
2. Allow the Editor to close and restart. Wait for the reopened project or a
   diagnostic.
3. Confirm Session's Code field now names `<Id>-module.dll` and your selected
   entity/pose survived.
4. Select the triangle, click **Add component**, and choose **Spinner**.
5. Inspect Spinner's **speed**. Its UI unit is degrees per second; the generated
   default is approximately 85.94 degrees/s (1.5 radians/s).
6. Click **Play**. Expect simulation time to advance and the triangle to rotate.
7. Click **Pause**; time and rotation stop. Click **Step**; one simulation tick
   advances. **Resume** continues. **Stop** restores the authored state captured
   when Play began, including unsaved authored changes that existed at that time.
8. Save in Editing. A scene changed while playing is not a way to author a
   permanent pose. Reset scene is also a reconstruction action, not Save.

Keyboard/mouse gameplay needs **Game input** in the viewport and the appropriate
focus/hover; the host cancels held controls on focus loss or blocking modals.
**Select** is for selection/editing. Confirm the active mode visually after Play.

Test a key the game actually binds. HUD direction buttons do not automatically
bind keyboard arrows. In the consumer follow-up, the user manually confirmed
Space in the Editor viewport; unsuccessful synthetic keypresses did not
establish an Editor keyboard defect. If automation produces no response, check
the foreground window, Game input, viewport focus and component enablement,
then record the injection method and manual comparison separately. The same
test must be observed separately in an exported player to claim player coverage.

## 4. Create and edit your own component

1. Select the intended entity in Editing, then **Add component**.
2. At the bottom, under **Create a C++ component**, enter `PlayerController`
   into **Name** and click **Create component and rebuild**.
3. Wait for reopening. The new component should be attached to the original
   selection. Creation writes reusable source and registry entries; other
   entities can later attach the same type.
4. Use **Open code** to open the project and file in VS Code, or open the game
   folder yourself in another code editor. Edit `src/components/PlayerController.hpp`
   and `.cpp` using the [Engine example](https://github.com/Sakamoto0110/PixieEngine/blob/ac48e01ed040ee607662e6cdf1f4ff9742c4b0f4/docs/handbook/gameplay.md#complete-example-free-top-down-movement). Do not edit generated registry files/hashes or
   template-owned CMake text. Save the source files in that editor.
5. Choose **Code > Build and reopen**. Wait and inspect errors, or confirm the
   component now exposes the example's **enabled** and **speed** fields.
6. Attach **Velocity2D** and **KeyboardControl** through Add component. Use the
   generic KeyboardControl, not `KeyboardControl2D (legacy)`. Remove Spinner
   if you want a nonrotating movement example. Save.
7. Play, choose Game input and use WASD in the viewport. Observe movement, release
   to stop, then Stop and check the authored pose is restored.

The build/reopen handoff can preserve unsaved authored content and selection;
Undo history and arbitrary mutable C++ Project state do not persist. Save before
routine rebuilds for an easy recovery point. If checking unsaved preservation,
make a small Inspector edit, build without saving and verify its value and `*`
after reopening. A successful compile without that observation is not evidence
of preservation. See [code authoring](code-authoring.md) for recovery details.

## 5. Save and reopen

1. Stop and press Ctrl+S. Verify Saved.
2. Use **File > New or open project...** to return to the start screen.
3. Reopen the practice project from recent projects (or Open project).
4. Verify its authored entity, pose, component types and configured values.
5. Play/Stop again to distinguish serialized content from an old in-memory session.

For an actual game also check assets, scene selection, camera and game-owned save
data as applicable. The Editor's scene save does not serialize all runtime memory.

## 6. Export from the menu and launch the player

1. Stop, save scene/source and finish any needed Build and reopen.
2. Choose **File > Export game...**. Select a new/empty output folder outside
   the project, such as `C:\Games\Exports\HandbookPractice-r1`.
3. Click **Export** and expand **Build log** for diagnostics. Preserve failure
   text before retrying in a fresh destination.
4. Open the successful output folder and launch its game executable. Keep all
   staged files together. Verify visible content and input in the standalone
   player; do not assume the Editor result establishes the player result.
5. Close the player normally. Keep the project and export paths in the report.

If the export log opens clipped at the window edge, resize/reposition it when
possible. Otherwise state that the log was unread and use the produced output,
selected runtime identity and actual player launch as separate evidence. Do
not report a success message you could not see. Before distribution, check that
asset license/notice files accompanied the exported assets; discovery of a font
does not automatically include the text file next to it.

Export writes to your local destination. For paired runtime selection and
asset limits, see [Engine export and troubleshooting](https://github.com/Sakamoto0110/PixieEngine/blob/ac48e01ed040ee607662e6cdf1f4ff9742c4b0f4/docs/handbook/export-and-troubleshooting.md#export-through-the-editor).

## Choose the world dimension

Choose **2D world** or **3D world** when creating the project or an independent
Scene. Switch between the start World and independent Scenes under
**Entities → Authoring destination**. In an existing unclassified scene,
set **World dimension** under **World properties** or **Scene properties**.
Save the scene to persist the choice. Classification reports incompatible
authored components and settings before changing the scene. Logical scopes
inherit the dimension of their World.

2D Worlds offer 2D shapes, physics, and cameras. 3D Worlds offer 3D model
placement and free 3D navigation. Input triggers, shared project assets, and
the game's screen and HUD layers work in both. GLB assets can be imported
and updated while editing a 2D destination and placed in a 3D destination.
Unclassified scenes keep the 2D and 3D viewport controls for compatibility.

## Import static 3D models from Blender

1. In Blender, export the objects as **glTF Binary (.glb)** with **+Y Up**,
   normals, UVs, and embedded textures. Enable custom properties for socket
   metadata and tangents for normal maps. The current assembly importer supports
   PNG, JPEG, and WebP textures. Disable mesh compression, animation, and
   punctual lights for this import. Required Draco or punctual-light extensions
   cause the import to fail. [Blender glTF export guide](https://docs.blender.org/manual/en/latest/addons/scene_gltf2.html)
2. In PixieEditor, open **Asset Manager**, then choose **Import → Static model
   (.glb)**. Models outside the project are copied into its `models/` folder.
3. Select the model, enter its X, Y, and Z coordinates, and click **Place in
   scene**. Place it again at another position to share the same asset between
   entities. Adjust an instance's rotation, scale, or visibility in its
   **StaticModel3D** Inspector section. Save the scene before opening it in the
   player.
4. Select **Reimport** on the model after exporting a revision from Blender.
   Choose the revised GLB. Every placement updates in the open session. A
   failed replacement keeps the current model and shows the import error.

This workflow requires an Engine SDK with static GLB authoring support.
Blender rigid bodies and lamps remain authoring data in this workflow.
Native 3D collision and lighting are available to game code.

The viewport and player frame the visible 3D models on the first draw.

In 3D, use the wheel to zoom around the pointer and drag with the middle
button to pan. Drag with the right button to look around. While holding the
right button, fly with **W/A/S/D**, move down or up with **Q/E**, and roll
with **Z/C**. Hold **Shift** to fly faster. **Frame 3D models** fits the scene
again. Moving or scaling an individual placement keeps the camera in place.

For an assembly with button sockets, import the console and its round,
square, and rectangular button GLBs. Select the placed console and set the
three button asset paths in **StaticModel3D**. The Editor fills these paths
on placement when `button_round.glb`, `button_square.glb`, and
`button_rect.glb` are beside the console in the project.

Open **Model assembly → Sockets** to install or remove a button, toggle its
outline, or return to the asset's default occupancy. Outlines start visible
for every slot. Use **Apply appearance** to save the cap tint, top label and
action ID for the selected slot, and **Test press** to preview the motion.
**Node hierarchy** shows the retained GLB nodes. Use **Reset slot** to clear its
saved settings. Reimport keeps per-slot settings when the revised asset retains
the same socket IDs and shapes.

## Continue from the first success

| Game need | UI route | Code/contract route |
|---|---|---|
| More objects | + Create, Inspector | Game-owned components and Entity lifetime |
| Per-object tuning | Generated component, reflected Inspector fields | Describe/Field; transient vs persisted state |
| Colliders/motors | Presets, Add component, Physics debug | [Movement guide](editor-movement.md), scene physics services |
| Lights/indicators | Add component, Lighting debug | [Lighting guide](lighting-authoring.md), Engine drawing chapter |
| Clickable HUD | External C++ and Build/reopen | ScreenCanvas helper; game-owned hit testing |
| Collision particles | Configure pools/effects, inspect Play | Read physics events, explicitly Emit |

For a handoff, save `CONSUMER-REPORT.md` in the game folder using the
[consumer report template](https://github.com/Sakamoto0110/PixieEngine/blob/ac48e01ed040ee607662e6cdf1f4ff9742c4b0f4/docs/handbook/consumer-report-template.md). Separate UI actions from external C++/asset edits,
direct observations from source review or user reports, and identify each build.
Include changed SDK selections and any manual export additions.

Report what was observed and what remains unverified. The accompanying Engine
handbook validation record identifies the local walkthrough actually executed;
this guide does not claim every feature in this table has been visually tested.
