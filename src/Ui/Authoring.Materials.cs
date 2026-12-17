using PixieEditor.Native;

namespace PixieEditor.Ui;

internal sealed partial class Authoring
{
    internal uint? CreateGlassMaterial()
    {
        return Guard(() =>
        {
            if (!session.AllowsWorld2D) throw new EngineException("Shared 2D materials require a 2D world.");
            var physics = session.TypeIndex("PhysicsMaterial2D");
            var render = session.TypeIndex("RenderMaterial2D");
            if (physics < 0 || render < 0)
                throw new EngineException("The active engine does not support shared 2D materials.");

            var names = session.Entities().Select(session.EntityName).ToHashSet();
            var name = "Glass";
            if (names.Contains(name))
            {
                var next = Enumerable.Range(2, names.Count).First(number => !names.Contains($"Glass {number}"));
                name = $"Glass {next}";
            }
            var entity = session.CreateEntity(name);
            try
            {
                session.AddComponent(entity, physics);
                session.Set(entity, physics, session.FieldIndex(physics, "friction"), new PixieValue { X = 0.25 });
                session.Set(entity, physics, session.FieldIndex(physics, "restitution"), new PixieValue { X = 0.1 });
                session.AddComponent(entity, render);
                session.Set(entity, render, session.FieldIndex(render, "tint"),
                    new PixieValue { X = 190, Y = 230, Z = 255, W = 110 });
                session.Set(entity, render, session.FieldIndex(render, "glassHighlight"), new PixieValue { X = 0.7 });
                Record($"creation of {name}", [entity], before: null, after: true);
            }
            catch
            {
                session.Destroy(entity);
                throw;
            }
            selection.Set(entity);
            return entity;
        });
    }
}
