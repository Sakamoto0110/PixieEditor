using PixieEditor.Native;

namespace PixieEditor.Ui;

// The entities chosen in the editor, in the order they were chosen, shared by the viewport, the
// entity list, and the inspector. The first is the one the inspector names; the anchor is where a
// Shift + click range in the list starts.
internal sealed class Selection
{
    private readonly List<uint> Chosen = [];

    public IReadOnlyList<uint> Items => Chosen;
    public uint? Anchor { get; private set; }
    public bool IsWorld { get; private set; }
    public ulong? Scope { get; private set; }
    public void SetWorld() { Clear(); IsWorld = true; }
    public void SetScope(ulong scope) { if (scope == 0) throw new ArgumentOutOfRangeException(nameof(scope)); Clear(); Scope = scope; }

    public bool Contains(uint entity) => Chosen.Contains(entity);

    // Only this entity.
    public void Set(uint entity) => Set([entity]);

    // Only these entities, in this order; the anchor stays at `anchor`, or moves to the first.
    public void Set(IEnumerable<uint> entities, uint? anchor = null)
    {
        Chosen.Clear();
        Add(entities);
        Anchor = anchor ?? (Chosen.Count > 0 ? Chosen[0] : null);
    }

    // These entities as well, after the ones already chosen.
    public void Add(IEnumerable<uint> entities)
    {
        IsWorld = false;
        Scope = null;
        foreach (var entity in entities)
        {
            if (!Chosen.Contains(entity))
                Chosen.Add(entity);
        }
    }

    // Adds the entity, or takes it out when it was chosen.
    public void Toggle(uint entity)
    {
        IsWorld = false;
        Scope = null;
        if (!Chosen.Remove(entity))
            Chosen.Add(entity);
        Anchor = entity;
    }

    public void Clear()
    {
        IsWorld = false;
        Scope = null;
        Chosen.Clear();
        Anchor = null;
    }

    /// <summary>Resolves selection and its anchor by scene ID after a World rebuild.</summary>
    /// <remarks>A missing selected Scene falls back to the World target. Missing entities drop out.</remarks>
    public void PreserveThrough(EngineSession session, Action rebuild)
    {
        var saved = Capture(session);
        rebuild();
        Restore(session, saved);
    }

    internal sealed record AuthoredSelection(bool World, ulong? Scope, ulong[] Entities, ulong? Anchor);

    internal AuthoredSelection Capture(EngineSession session) =>
        new(IsWorld, Scope, Chosen.Select(session.SceneId).OfType<ulong>().ToArray(),
            Anchor is { } anchor ? session.SceneId(anchor) : null);

    internal void Restore(EngineSession session, AuthoredSelection saved)
    {
        if (saved.Scope is { } scope && session.SceneScopes().Any(s => s.Id == scope)) SetScope(scope);
        else if (saved.World || saved.Scope != null) SetWorld();
        else Set(saved.Entities.Select(session.Find).OfType<uint>(),
            saved.Anchor is { } anchor ? session.Find(anchor) : null);
    }

    // Drops the entities that no longer exist, such as one deleted in the viewport.
    public void Prune(EngineSession session)
    {
        if (Scope is { } scope && !session.SceneScopes().Any(s => s.Id == scope)) SetWorld();
        Chosen.RemoveAll(entity => !session.IsAlive(entity));
        if (Anchor is { } anchor && !session.IsAlive(anchor))
            Anchor = null;
    }
}
