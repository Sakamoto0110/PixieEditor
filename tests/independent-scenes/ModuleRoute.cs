using PixieEditor.Native;

internal static class ModuleRoute
{
    internal static string Build(EngineSdk sdk, string project, string work, ulong first, ulong second, ulong invalid)
    {
        SdkRequirements.Adopt(project, sdk);
        ProjectBuild.AddCode(project, sdk);
        var cmake = Path.Combine(project, "CMakeLists.txt");
        var cmakeText = File.ReadAllText(cmake).ReplaceLineEndings("\n");
        var template = File.ReadAllText(sdk.Generation!.CMakeTemplate).ReplaceLineEndings("\n")
            .Replace("@PIXIE_ID@", "Independent", StringComparison.Ordinal);
        const string option = "@PIXIE_GENERATED_CANDIDATE_OPTION@";
        if (cmakeText != template.Replace(option, "", StringComparison.Ordinal))
            throw new InvalidOperationException("Generated CMake template changed.");
        File.WriteAllText(cmake, template.Replace(option, "CANDIDATE_AUTHORING", StringComparison.Ordinal));
        var header = Path.Combine(project, "src", "IndependentProject.hpp");
        var headerText = File.ReadAllText(header);
        const string buildDeclaration = "void Build(pixie::World& world, pixie::Camera2D& camera) override;";
        File.WriteAllText(header, headerText.Replace(buildDeclaration, buildDeclaration +
            "\n    void BeforeStep(pixie::World& world, pixie::Camera2D& camera, const pixie::Input& input) override;",
            StringComparison.Ordinal));
        var source = Path.Combine(project, "src", "IndependentProject.cpp");
        File.AppendAllText(source, $$"""

            #include "pixie/runtime/ProjectDestination.hpp"
            #include <iterator>
            #include <stdexcept>

            void IndependentProject::BeforeStep(pixie::World& world, pixie::Camera2D& camera, const pixie::Input& input) {
                pixie::SceneProject::BeforeStep(world, camera, input);
                using enum pixie::DestinationTransitionStatus;
                using pixie::DestinationId;
                constexpr DestinationId first = 0x{{first:x16}}ULL;
                constexpr DestinationId second = 0x{{second:x16}}ULL;
                constexpr DestinationId invalid = 0x{{invalid:x16}}ULL;
                constexpr DestinationId unknown = ~DestinationId{};
                constexpr DestinationId worldId = pixie::kWorldDestination;
                constexpr DestinationId activeIds[] = {worldId, first, first, first, second, first, worldId, first, worldId};
                constexpr DestinationId requests[] = {first, unknown, invalid, second, first, worldId, first, worldId};
                constexpr pixie::DestinationTransitionStatus results[] = {
                    None, Completed, Refused, Refused, Completed, Completed, Completed, Completed, Completed};
                // This value is deliberately game-owned and survives fresh Project instances.
                static unsigned progress = 0;
                if (progress >= std::size(activeIds)) return;
                const auto active = pixie::ActiveDestination(world);
                const auto last = pixie::LatestDestinationTransition(world);
                if (active != activeIds[progress] || last.status != results[progress])
                    throw std::runtime_error("Unexpected destination or transition result.");
                if (progress < std::size(requests)) {
                    const auto next = requests[progress];
                    if (pixie::RequestDestination(world, next) != pixie::DestinationRequest::Queued ||
                        pixie::RequestDestination(world, next) != pixie::DestinationRequest::Busy ||
                        pixie::ActiveDestination(world) != active ||
                        pixie::LatestDestinationTransition(world).status != Pending)
                        throw std::runtime_error("A request did not wait for the simulation boundary.");
                }
                ++progress;
            }
            """);
        var plan = ProjectBuild.Prepare(project, sdk, temporaryRoot: Path.Combine(work, "module-cache"));
        using var build = new ProjectBuild(plan, stageModuleForEditor: true);
        build.Start();
        if (!SpinWait.SpinUntil(() => build.Finished, TimeSpan.FromMinutes(6)))
            throw new TimeoutException("The installed-SDK module build timed out.");
        File.WriteAllLines(Path.Combine(work, "module-build.log"), build.Lines);
        var module = build.BuiltLibrary ?? throw new InvalidOperationException(build.Problem);
        Console.WriteLine($"Module {module} SHA-256 {EngineSdk.HashFile(module)}");
        return module;
    }
}
