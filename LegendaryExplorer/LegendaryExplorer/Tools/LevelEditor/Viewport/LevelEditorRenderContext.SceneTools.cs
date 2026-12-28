using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace LegendaryExplorer.Tools.LevelEditor;

//Box selection, actors hidden by hand, and finding the floor below a point
public partial class LevelEditorRenderContext
{
    #region Box selection

    /// <summary>A box was dragged around <c>actors</c> (none, for an empty box). The flag is whether they're added to the selection instead of replacing it</summary>
    public event Action<IReadOnlyList<ActorProxy>, bool> ActorsBoxed;

    private (int X, int Y)? boxStart;
    private (int X, int Y) boxEnd;
    private bool boxAdds;

    /// <summary>A selection box is being dragged (Ctrl+Alt+left drag, as in UE3's editor)</summary>
    public bool IsBoxSelecting => boxStart is not null;

    private bool BeginBoxSelect(int x, int y, ModifierKeys modifiers)
    {
        const ModifierKeys boxKeys = ModifierKeys.Control | ModifierKeys.Alt;
        if ((modifiers & boxKeys) != boxKeys || HitBufferView is null || PlaceAt is not null || TerrainSculpt is not null) return false;
        boxStart = boxEnd = (x, y);
        boxAdds = modifiers.HasFlag(ModifierKeys.Shift);
        //(as for an Alt+drag of the widget: Alt's release mustn't open the window's menu)
        altReleaseOwed = true;
        return true;
    }

    private void EndBoxSelect(DragEndReason reason)
    {
        if (boxStart is not { } start) return;
        //(first, so that what the selection's change does finds no drag under way)
        boxStart = null;
        //a click that barely moved isn't a box
        if (reason is DragEndReason.Cancelled || Math.Abs(start.X - boxEnd.X) <= 3 && Math.Abs(start.Y - boxEnd.Y) <= 3) return;
        ActorsBoxed?.Invoke(ActorsWithin(start, boxEnd), boxAdds);
    }

    private (int MinX, int MinY, int MaxX, int MaxY) ClampBox((int X, int Y) a, (int X, int Y) b) =>
        (Math.Clamp(Math.Min(a.X, b.X), 0, Width - 1), Math.Clamp(Math.Min(a.Y, b.Y), 0, Height - 1),
            Math.Clamp(Math.Max(a.X, b.X), 0, Width - 1), Math.Clamp(Math.Max(a.Y, b.Y), 0, Height - 1));

    /// <summary>
    /// The actors that can be seen in a box of the viewport, and nowhere outside it: a box around the props in a room gets those, not the floor and walls
    /// behind them, nor what's behind the walls
    /// </summary>
    private List<ActorProxy> ActorsWithin((int X, int Y) a, (int X, int Y) b)
    {
        if (HitBufferView is null || Width <= 0 || Height <= 0) return [];
        var (minX, minY, maxX, maxY) = ClampBox(a, b);
        ReadOnlySpan<int> ids = MemoryMarshal.Cast<SharpDX.Color, int>(ReadHitTestData(0, 0, Width - 1, Height - 1));
        var inside = new HashSet<int>();
        var outside = new HashSet<int>();
        int last = -1;
        bool lastInside = false;
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int id = ids[y * Width + x];
                bool within = x >= minX && x <= maxX && y >= minY && y <= maxY;
                //(neighboring pixels are mostly the same actor's)
                if (id == last && within == lastInside) continue;
                (last, lastInside) = (id, within);
                (within ? inside : outside).Add(id);
            }
        }
        inside.ExceptWith(outside);
        var actors = new List<ActorProxy>();
        foreach (int id in inside)
        {
            if (HitProxies.TryGetAt(id, out var hit) && IsHitProxyVisible(hit) && HitActor(hit) is { } actor && !actors.Contains(actor)) actors.Add(actor);
        }
        return actors;
    }

    private static readonly Vector4 BoxColor = new(1, 1, 1, 1);

    private void DrawSelectionBox()
    {
        if (boxStart is not { } start || Width <= 0 || Height <= 0) return;
        var (minX, minY, maxX, maxY) = ClampBox(start, boxEnd);
        Vector3 topLeft = Corner(minX, minY), topRight = Corner(maxX, minY), bottomLeft = Corner(minX, maxY), bottomRight = Corner(maxX, maxY);
        UIPrimitives.AddLine(topLeft, topRight, BoxColor, BatchedPrimitives.NoHitId);
        UIPrimitives.AddLine(topRight, bottomRight, BoxColor, BatchedPrimitives.NoHitId);
        UIPrimitives.AddLine(bottomRight, bottomLeft, BoxColor, BatchedPrimitives.NoHitId);
        UIPrimitives.AddLine(bottomLeft, topLeft, BoxColor, BatchedPrimitives.NoHitId);

        //away from the near plane, where a float is too coarse far from the world's origin
        Vector3 Corner(int x, int y)
        {
            var (origin, direction) = GetPixelRay(x, y);
            return origin + direction * 100;
        }
    }

    #endregion

    #region Hidden actors

    //by ID, so that an actor stays hidden when its view is rebuilt
    private readonly HashSet<ActorId> hiddenActors = [];

    /// <summary>How many actors are hidden by hand (<see cref="HideActors"/>)</summary>
    public int HiddenActorCount => hiddenActors.Count;

    /// <summary>Whether it was hidden by hand. It's still drawn while it's selected, as actors hidden in other ways are</summary>
    public bool IsHiddenByUser(ActorProxy actor) => hiddenActors.Count > 0 && hiddenActors.Contains(actor.Id);

    /// <summary>Stops drawing actors in the viewport only: nothing of the level changes</summary>
    public void HideActors(IEnumerable<ActorProxy> actors) => hiddenActors.UnionWith(actors.Select(a => a.Id));

    public void ShowHiddenActors() => hiddenActors.Clear();

    #endregion

    /// <summary>
    /// The nearest surface straight down from <paramref name="from"/>: the level's geometry (its BSP and the meshes with static shadowing, as for
    /// <see cref="PlacementAt(int, int)"/>) or a terrain. Null if there's none, or if it starts inside solid BSP
    /// </summary>
    /// <param name="ignoredMeshes">Meshes that aren't a floor: those of the actor being put on it</param>
    internal (Vector3 Point, Vector3 Normal)? FloorBelow(Vector3 from, IReadOnlySet<MeshStaticLighting> ignoredMeshes)
    {
        float? nearest = null;
        Vector3 normal = Vector3.UnitZ;
        if (GetLevelGeometry(out _, current: true).FirstHit(from, from - Vector3.UnitZ * HalfWorldMax, out Vector3? hitNormal, ignoredMeshes) is { } fraction)
        {
            float distance = fraction * HalfWorldMax;
            //(no normal, right where it starts, is the solid it starts in)
            if (hitNormal is null && distance < 0.5f) return null;
            nearest = distance;
            normal = hitNormal ?? Vector3.UnitZ;
        }
        foreach (var terrain in DrawList_3D.OfType<TerrainProxy>())
        {
            if (terrain.RayHit(from, -Vector3.UnitZ, nearest ?? HalfWorldMax) is not { } distance || distance >= nearest) continue;
            nearest = distance;
            normal = terrain.SurfaceNormalAt(from - Vector3.UnitZ * distance) is { } up && up.LengthSquared() > 0 ? Vector3.Normalize(up) : Vector3.UnitZ;
            if (normal.Z < 0) normal = -normal;
        }
        return nearest is { } down ? (from - Vector3.UnitZ * down, normal) : null;
    }
}
