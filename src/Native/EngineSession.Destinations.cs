using System.Text;

namespace PixieEditor.Native;

public sealed unsafe partial class EngineSession
{
    internal readonly record struct Destination(ulong Id, string Name)
    {
        internal string Label => Id == 0 ? Name : $"{Name} ({Id:x16})";
    }

    internal bool SupportsIndependentScenes =>
#if PIXIE_INDEPENDENT_SCENES
        ProjectFolder != null;
#else
        false;
#endif

    internal int DestinationCount
    {
        get
        {
#if PIXIE_INDEPENDENT_SCENES
            if (SupportsIndependentScenes)
            {
                Check(PixieCapi.ProjectDestinationCount(Handle, out var count), "count playable destinations");
                if (count is < 1 or > 1_000_000) throw new EngineException("Invalid playable destination count.");
                return count;
            }
#endif
            return 1;
        }
    }

    internal Destination[] Destinations()
    {
#if PIXIE_INDEPENDENT_SCENES
        if (SupportsIndependentScenes)
        {
            var entries = new Destination[DestinationCount];
            for (var index = 0; index < entries.Length; ++index)
            {
                Check(PixieCapi.ProjectDestinationAt(Handle, index, out _, null, 0, out var length),
                    "measure a playable destination name");
                var text = DestinationText(length);
                fixed (byte* buffer = text)
                {
                    Check(PixieCapi.ProjectDestinationAt(Handle, index, out var id, buffer, text.Length, out var actual),
                        "read a playable destination name");
                    entries[index] = new(id, ReadDestinationText(text, actual));
                }
            }
            return entries;
        }
#endif
        return [new(0, "World")];
    }

    internal ulong ActiveDestinationId
    {
        get
        {
#if PIXIE_INDEPENDENT_SCENES
            if (SupportsIndependentScenes)
            {
                Check(PixieCapi.ProjectDestinationActive(Handle, out var id), "read the active playable destination");
                return id;
            }
#endif
            return 0;
        }
    }

    internal ulong CreateDestination(string name, SceneDimension dimension = SceneDimension.Legacy)
    {
        RequireDestinationEditing();
#if PIXIE_INDEPENDENT_SCENES
        name = DestinationName(name);
        var result = GameLibrary.SupportsSceneDimensions && dimension != SceneDimension.Legacy
            ? CreateTypedDestination(Handle, name, dimension, out var id)
            : PixieCapi.ProjectDestinationCreate(Handle, name, out id);
        Check(result, "create an independent Scene");
        return id;
#else
        throw new EngineException("This Engine SDK does not support independent Scenes.");
#endif
    }

    internal void RenameDestination(ulong id, string name)
    {
        RequireDestinationEditing();
#if PIXIE_INDEPENDENT_SCENES
        Check(PixieCapi.ProjectDestinationRename(Handle, id, DestinationName(name)), "rename the independent Scene");
#endif
    }

    internal void SelectDestination(ulong id)
    {
        if (id == ActiveDestinationId) return;
        RequireDestinationEditing();
        PrepareBindingsReplacement();
#if PIXIE_INDEPENDENT_SCENES
        Check(PixieCapi.ProjectDestinationSelect(Handle, id), "open the playable destination for editing");
        ++BindingRevision;
#endif
    }

    internal (ulong Id, string Message)? DestinationRefusal()
    {
#if PIXIE_INDEPENDENT_SCENES
        if (SupportsIndependentScenes && !Editing)
        {
            Check(PixieCapi.ProjectDestinationTransition(Handle, out var status, out _, null, 0, out var length),
                "read playable destination transition status");
            if (status == (int)PixieDestinationTransitionStatus.Refused)
            {
                var text = DestinationText(length);
                fixed (byte* buffer = text)
                {
                    Check(PixieCapi.ProjectDestinationTransition(Handle, out _, out var id, buffer, text.Length, out var actual),
                        "read the playable destination transition diagnostic");
                    return (id, ReadDestinationText(text, actual));
                }
            }
        }
#endif
        return null;
    }

    private void RequireDestinationEditing()
    {
        Edits.RequireMutation();
        if (!SupportsIndependentScenes) throw new EngineException("This Engine SDK does not support independent Scenes.");
        if (!Editing) throw new EngineException("Stop Play before changing playable destinations.");
    }

#if PIXIE_INDEPENDENT_SCENES
    private static string DestinationName(string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 256 || name.Contains('\0'))
            throw new EngineException("Scene names must contain 1 to 256 characters without NUL.");
        return name;
    }

    private static byte[] DestinationText(int length)
    {
        if (length < 0 || length > 1024 * 1024) throw new EngineException("Invalid playable destination text length.");
        return new byte[length + 1];
    }

    private static string ReadDestinationText(byte[] text, int length)
    {
        if (length < 0 || length >= text.Length || Array.IndexOf(text, (byte)0) != length)
            throw new EngineException("Invalid playable destination text termination.");
        try { return new UTF8Encoding(false, true).GetString(text, 0, length); }
        catch (DecoderFallbackException) { throw new EngineException("Invalid UTF-8 in playable destination text."); }
    }
#endif

    internal event Action? RuntimeWorldReplaced;
    private ulong? RuntimeWorldRevision() => SupportsIndependentScenes && !Editing ? ProjectRevision().WorldRevision : null;

    private void ObserveRuntimeWorld(ulong? previous)
    {
        if (previous is not { } revision || ProjectRevision().WorldRevision == revision) return;
        ++BindingRevision;
        RuntimeWorldReplaced?.Invoke();
    }
}
