using System.Numerics;
using PixieEditor.Editing;
using PixieEditor.Native;

namespace PixieEditor.Ui;

internal sealed partial class Authoring
{
    internal uint? PlaceStaticModel(string path, Vector3 position) => Guard<uint?>(() =>
    {
        if (!session.AllowsWorld3D) throw new EngineException("Placing a static model requires a 3D world.");
        var type = session.TypeIndex("StaticModel3D");
        if (type < 0 || !GameLibrary.SupportsStaticModels)
            throw new EngineException("Select an Engine SDK with static GLB support.");
        if (session.ProjectFolder is not { } project || !session.Editing)
            throw new EngineException("Place static models in Edit mode.");

        EngineSession.ValidateStaticModel(ProjectAssets.AssetFile(project, path, ".glb"));
        var name = UniqueEntityName(session.Entities().Select(session.EntityName).ToHashSet(),
            Path.GetFileNameWithoutExtension(path));
        var entity = session.CreateEntity(name);
        try
        {
            session.AddComponent(entity, type);
            session.SetText(entity, type, session.FieldIndex(type, "model"), path);
            session.Set(entity, type, session.FieldIndex(type, "x"), new PixieValue { X = position.X });
            session.Set(entity, type, session.FieldIndex(type, "y"), new PixieValue { X = position.Y });
            session.Set(entity, type, session.FieldIndex(type, "z"), new PixieValue { X = position.Z });
            if (GameLibrary.SupportsModelAssemblies)
            {
                var folder = Path.GetDirectoryName(path)?.Replace('\\', '/');
                foreach (var (field, file) in new[] { ("buttonRound", "button_round.glb"),
                    ("buttonSquare", "button_square.glb"), ("buttonRect", "button_rect.glb") })
                {
                    var reference = string.IsNullOrEmpty(folder) ? file : $"{folder}/{file}";
                    if (File.Exists(Path.Combine(project, reference)))
                        session.SetText(entity, type, session.FieldIndex(type, field), reference);
                }
            }
            Record($"placement of {Describe(entity)}", [entity], before: null, after: true);
        }
        catch (EngineException)
        {
            session.Destroy(entity);
            throw;
        }
        selection.Set(entity);
        return entity;
    });
}
