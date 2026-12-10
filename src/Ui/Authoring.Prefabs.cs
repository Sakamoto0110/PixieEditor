using PixieEditor.Editing;
using PixieEditor.Native;

namespace PixieEditor.Ui;

internal sealed partial class Authoring
{
    internal string? SavePrefab(string name) => Guard(() =>
    {
        if (!Recording || session.ProjectFolder is not { } project)
            throw new EngineException("Prefabs are saved from a project in Edit mode.");
        var chosen = selection.Items.ToArray();
        if (chosen.Length == 0 || chosen.Any(entity => session.SceneId(entity) == null))
            throw new EngineException("Select authored scene entities to save a prefab.");
        return ProjectPrefab.Save(project, name, session.Snapshot(chosen));
    });

    internal bool InstantiatePrefab(string path, (double X, double Y)? placement = null) => Guard(() =>
    {
        if (!Recording || session.ProjectFolder is not { } project)
            throw new EngineException("Prefabs are instantiated in a project in Edit mode.");
        var snapshot = ProjectPrefab.Load(project, path, placement);
        var name = $"instance of {Path.GetFileName(path)}";
        if (session.SceneFormatVersion == 2)
        {
            if (SceneEditor == null) throw new EngineException("Version 2 prefab instantiation requires candidate publication.");
            SceneEditor.EditFragment(name, snapshot, [], newIds: true);
            return true;
        }

        var parenting = session.HasParenting;
        bool Restore()
        {
            var entities = session.Restore(snapshot, newIds: true);
            selection.Set(entities);
            if (!parenting) Record(name, entities, before: null, after: true);
            return true;
        }
        return parenting ? RecordParentingChange(name, Restore) : Restore();
    });
}
