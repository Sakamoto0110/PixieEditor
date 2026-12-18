# Develop PixieEditor

[Documentation index](README.md) · [Launch options](launch-options.md)

Open `Pixie.Workspace.slnf` at the Pixie workspace root in Visual Studio.
It references `src/PixieEditor.csproj` through the workspace solution.
Build a standalone checkout with `eng/build.ps1` and an installed SDK.

Build with .NET SDK 10.0.403 and an explicit installed PixieEngine SDK. A public
SDK supplies the normal application bindings. A private SDK and
PixieDevelopmentTools=true enable the qualification application. Use separate
configurations and outputs for the two profiles.

```powershell
./eng/build.ps1 -SdkRoot $publicSdk -CatalogSha256 $publicHash -Locked
./eng/build.ps1 -SdkRoot $privateSdk -CatalogSha256 $privateHash -Configuration Debug -Development -Locked
```

The build script reads the binding pins from the verified SDK catalog. Pass
`-NuGetConfig` to restore from an offline feed and `-PublishDirectory` to
produce a public application artifact.

Pass PixieBuildSdkRoot as an absolute path. Select the trusted catalog hash with
PixieBuildSdkCatalogSha256. Pass the catalog's SHA-256 pins for the binding, props,
metadata and C header using PixieBuildSdkBindingSha256, PixieBuildSdkPropsSha256,
PixieBuildSdkMetadataSha256 and PixieBuildSdkHeaderSha256. The build verifies the
files before compiling. SDK selection at launch is a separate input.

The Editor accepts SDK module identity contracts 1 and 2. With contract 2,
code authoring can use a newer compatible MSVC toolset. Install an x64
Microsoft Visual C++ Redistributable at least as recent as the native game
compiler. The Editor prefers the installed system runtime to support that
combination. Historical contract 1 Editor packages retain their app-local CRT.

Independent Scenes require the Engine's generated bindings and a matching
runtime with C API revision 29. A build against a previous SDK retains the
legacy scene workflow. Selection of a native runtime continues to require the
same C API revision as the Editor was compiled against.

The normal build restores the locked PixieInspector and PixieInspector.ImGui
0.4.0 packages. To reproduce the historical workspace baseline, supply its
sealed offline feed and set PixieInspectorPackageVersion to 0.3.0-pixie021.3.
That version selects `src/packages.inspector-selected.lock.json`.

For the Editor-to-SDK boundaries in a live session, see the
[architecture guide](architecture.md#project-admission-and-world-replacement).

## Rehearse the Windows x64 release

Supply the Engine workflow artifact directory containing `release.json` and
the SDK ZIP. Obtain the trusted ZIP and catalog hashes from the approved
Engine run. Choose a new output directory.

```powershell
python -B eng/rehearse-release.py `
    --engine-assets $engineAssets `
    --sdk-archive-sha256 $archiveHash `
    --sdk-catalog-sha256 $catalogHash `
    --out $candidate
```

The rehearsal verifies both SDK hashes and the inventory. It restores the
Editor and Inspector packages from NuGet.org into a fresh cache in locked
mode, and writes the Windows x64 ZIP, receipt and checksums under `assets/`.
Pass `--inspector-feed` to use an offline directory with both Inspector
packages at its root. NuGet verifies their content hashes in
`src/packages.lock.json` during locked restore.
Pass `--upstream-feed` to provide an offline mirror of the remaining packages,
or all packages when `--inspector-feed` is omitted.
The [native provenance manifest](../eng/native/win-x64/release-provenance.json)
records the admitted DLLs, verified notice inputs and outstanding evidence.
Use `--rebuild-native` to compile the Windows x64 ImGui DLLs from the checked-in
[source pins](../eng/native/win-x64/rebuild/pins.json). The recipe requires the
recorded MSVC and Windows SDK versions, Visual Studio's vcpkg, CMake, Ninja
and network access to the pinned sources. It checks generated binding layouts,
native exports and runtime imports before staging the replacements. The
candidate includes `native-build.json` with the toolchain identities, source
and DLL hashes, and the static Brotli decoder evidence.
The packaged Hexa backend imports the Vulkan loader even for an OpenGL Editor
session. The candidate also requires .NET Runtime 10 x64.

The Windows workflow runs the same command. Select the approved Engine
repository, run ID, artifact name, and both SDK hashes. To use an Inspector
artifact, provide its repository, run ID, and artifact name together. A
same-repository Inspector artifact uses the workflow token. Configure
`PIXIE_SDK_ARTIFACT_TOKEN` for cross-repository artifact downloads. If an
existing public Engine release mirrors the approved run, supply its tag and
the trusted run receipt SHA-256. The workflow verifies the receipt, SDK ZIP,
and catalog against their trusted hashes. The verification artifact is
retained for 30 days.

## Local Editor data and test inputs

### Compatible project SDK updates

SDK package hashes identify exact build inputs; they do not by themselves define
source-project compatibility. SDK 0.4 candidates declare an inventoried
`projectCompatibility` policy. The Editor admits a supported `projectContract`
or an explicitly mapped legacy hash-only requirement, preserving the original
`.pixie-code/sdk.json`. An optional `exactSdk: true` retains exact selection for
reproducible qualification. Unknown predecessors remain unverified; version
numbers never imply compatibility automatically.

The Engine owns the policy consumed by CMake, the Editor and public export.
All other project requirements still apply. Native runtime/module identity stays
exact: rebuild project source into the selected SDK's cache instead of loading
an old DLL. A new package must qualify unchanged predecessor projects, rebuild,
reload and export before its compatibility claim is published. VAW baseline
approval remains a separate operation.

The focused SDK selection suite covers known predecessors, different hashes
sharing a supported contract, exact locks, unknown and unsupported requirements,
and preservation of project bytes. Synthetic admission checks do not establish
native ABI or release qualification.

The dock layout lives under the PixieEditor application-data directory.
Use --import-layout with an absolute legacy file path to import it when no
current layout exists. Development tests can supply an isolated --layout path.
The capture runner accepts the private SDK and explicit project or module
artifact. Legacy source fixtures must supply PIXIE_TEST_ENGINE_FIXTURE_ROOT.

## Application assets

The editor's icon, on its executable and its window, is the neko mark of the shared asset store
(`vdr` alias `neko-purple-light`), copied into `src/assets/` with `vdr cp` under its curated
name. The window takes its 32-bit frames as pixels through GLFW, so it shows on every host.

Exact managed/native dependency selections belong to [DEPENDENCIES.md](../DEPENDENCIES.md)
and the project/build manifests; this guide does not maintain a second version list.

## Documentation governance

Use the [documentation policy](governance/documentation-policy.md) for planning,
evidence ownership and roadmap closure.

## Void Agent Workplace

The workspace owns project profiles outside the VAW source repository. The
active Pixie family contains Engine, Editor, Inspector and Lib. Resolve the
selected profile and workplace revisions through the launcher instead of treating
a revision quoted in this guide as current. Product contracts remain independently owned.
The Editor's `vaw-local` remote is a local binding identity, not publication.

Use the activated workspace launcher from the project root in PowerShell 7:

```powershell
& ../.governance/vaw.ps1 -Action resolve-project-binding -Arguments @{ RepositoryPath = (Get-Location).Path }
& ../.governance/vaw.ps1 -Action resolve-workplace-binding -Arguments @{ WorkplacePath = (Resolve-Path ..).Path }
```

The launcher selects external profiles, the explicit registry, and the installed
package set. Require `bound` for the project and `workplace_bound` for the family.
Read `profileRevision` from the project resolution and `workplaceRevision` from
the workplace resolution; these are separate revision sequences.
Its activation receipt records the platform location, exact pins, packages and
shared-policy hash. The shared policy is materialized from the workspace's
versioned configuration; runtime copies and coordination records are local.

Do not use an old VAW checkout's default profile directory after rebind. A
binding grants no publication authority. Standalone project build and validation
still work without VAW. Never run `git clean -x` on the enclosing VAW checkout:
its ignored `projects/` contains independent repositories and unpushed work.
