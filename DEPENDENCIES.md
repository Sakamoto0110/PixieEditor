# Dependencies

PixieEditor targets .NET 10. Its C# interop binding and native metadata come
from the explicitly selected installed PixieEngine SDK. The Editor maintains
its own product version.

The Editor uses PixieInspector and PixieInspector.ImGui 0.4.0, including the
chain and lock APIs. The default restore and release rehearsal use the same
package hashes from `src/packages.lock.json`. The workspace's historical
baseline can still select its sealed 0.3.0-pixie021.3 core and view pair.
Hexa.NET.GLFW 1.0.5 supplies the managed bindings. Windows x64 builds carry
the GLFW DLL and license from the pinned build SDK and verify the DLL against
the selected profile and configuration. A public Editor package carries
the SDK's authoring/Release DLL. At launch, the Editor uses the selected SDK
profile's GLFW. The packaged DLL supports the start screen before an SDK is
selected. Selecting an SDK with different GLFW bytes restarts the Editor
before it opens or creates a project.

The Spritesheet Builder uses StbImageSharp 2.30.16 to decode PNGs to RGBA
and StbImageWriteSharp 1.16.7 to encode packed PNGs. The Engine SDK handles
decoding and rendering the saved atlas in the Editor viewport and player.
