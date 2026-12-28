using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorer.Tools.LevelEditor;

//Editing shortcuts UE3's own editor has: snapping to the floor, selecting matching actors, hiding actors, camera bookmarks and the wireframe view
public partial class LevelEditor
{
    public ICommand SnapToFloorCommand { get; private set; }
    public ICommand AlignToFloorCommand { get; private set; }
    public ICommand SelectSameMeshCommand { get; private set; }
    public ICommand SelectSameMaterialCommand { get; private set; }
    public ICommand SelectSameClassCommand { get; private set; }
    public ICommand InvertSelectionCommand { get; private set; }
    public ICommand HideSelectedCommand { get; private set; }
    public ICommand HideUnselectedCommand { get; private set; }
    public ICommand UnhideAllCommand { get; private set; }

    private void LoadSceneToolCommands()
    {
        SnapToFloorCommand = new GenericCommand(() => SnapToFloor(align: false), () => CanMutateScene && HasSelection);
        AlignToFloorCommand = new GenericCommand(() => SnapToFloor(align: true), () => CanMutateScene && HasSelection);
        SelectSameMeshCommand = new GenericCommand(() => SelectMatching(MeshKeys, "mesh"), () => HasSelection);
        SelectSameMaterialCommand = new GenericCommand(() => SelectMatching(MaterialKeys, "material"), () => HasSelection);
        SelectSameClassCommand = new GenericCommand(() => SelectMatching(static actor => [actor.ClassName], "class"), () => HasSelection);
        InvertSelectionCommand = new GenericCommand(InvertSelection, PackageIsLoaded);
        HideSelectedCommand = new GenericCommand(HideSelected, () => HasSelection);
        HideUnselectedCommand = new GenericCommand(HideUnselected, () => HasSelection);
        UnhideAllCommand = new GenericCommand(UnhideAll, () => RenderContext.HiddenActorCount > 0);
    }

    private static bool IsTextEditorFocused => Keyboard.FocusedElement is TextBoxBase or PasswordBox or ComboBox { IsEditable: true };

    //the outliner's list would take End itself, to select its last row
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && e.Key is Key.End && HasSelection && MeshExportsList.IsKeyboardFocusWithin && RunSceneToolKey(e)) e.Handled = true;
    }

    /// <summary>Runs the shortcut a key press is, if it's one of these tools'</summary>
    private bool RunSceneToolKey(KeyEventArgs e)
    {
        if (IsTextEditorFocused || RenderContext.IsDragging || !PackageIsLoaded()) return false;
        ModifierKeys modifiers = Keyboard.Modifiers;
        if (e.Key is >= Key.D1 and <= Key.D9 && modifiers is ModifierKeys.None or ModifierKeys.Control)
        {
            int number = e.Key - Key.D0;
            if (e.IsRepeat) return true;
            if (modifiers is ModifierKeys.Control) SetBookmark(number);
            else GoToBookmark(number);
            return true;
        }
        ICommand command = (modifiers, e.Key) switch
        {
            (ModifierKeys.None, Key.End) => SnapToFloorCommand,
            (ModifierKeys.Shift, Key.End) => AlignToFloorCommand,
            (ModifierKeys.None, Key.H) => HideSelectedCommand,
            (ModifierKeys.Shift, Key.H) => HideUnselectedCommand,
            (ModifierKeys.Control, Key.H) => UnhideAllCommand,
            (ModifierKeys.Control, Key.I) => InvertSelectionCommand,
            _ => null
        };
        if (command is not null)
        {
            if (!command.CanExecute(null)) return false;
            if (!e.IsRepeat) command.Execute(null);
            return true;
        }
        if (modifiers is not ModifierKeys.None) return false;
        switch (e.Key)
        {
            case Key.NumPad1:
                IsFrontView = !IsFrontView;
                return true;
            case Key.NumPad3:
                IsSideView = !IsSideView;
                return true;
            default:
                return false;
        }
    }

    private bool _showWireframe;
    /// <summary>Draw the scene's meshes as wireframes</summary>
    public bool ShowWireframe
    {
        get => _showWireframe;
        set => SetProperty(ref _showWireframe, value);
    }

    #region Snap to floor

    /// <summary>
    /// Moves each selected actor straight up or down so that it rests on the floor under it, as one undo step. The lowest go first, so that a stack stays one
    /// </summary>
    /// <param name="align">Also stands it on the floor's slope. It keeps its yaw, but not its pitch and roll</param>
    private void SnapToFloor(bool align)
    {
        if (!CanMutateScene) return;
        CancelViewportDrag();
        var targets = SelectedActors.Where(a => a is not TerrainProxy && a.HasSpatialRepresentation && !a.IsReadOnly).OrderBy(a => Bottom(SolidBounds(a))).ToArray();
        if (targets.Length == 0)
        {
            StatusBar_LeftMostText.Text = "None of the selected actors can be moved.";
            return;
        }
        var changes = new List<(ActorProxy Actor, TransformSnapshot Before, TransformSnapshot After)>();
        int missed = 0;
        //(its moves are recorded as one step below, not one for each value set)
        ActorProxy watched = selectedActor;
        if (watched is not null) watched.PropertyChanged -= OnActorPropertyChanged;
        try
        {
            foreach (var actor in targets)
            {
                TransformSnapshot before = actor.SnapshotTransform();
                if (!(align && IsSolid(actor) ? StandOnFloor(actor) : DropToFloor(actor)))
                {
                    actor.RestoreTransform(before);
                    missed++;
                    continue;
                }
                TransformSnapshot after = actor.SnapshotTransform();
                if (!before.Equals(after)) changes.Add((actor, before, after));
            }
        }
        finally
        {
            if (watched is not null)
            {
                watched.PropertyChanged += OnActorPropertyChanged;
                _preEditSnapshot = watched.SnapshotTransform();
            }
            LightDiagnosticsStale = true;
            if (changes.Count > 0)
            {
                string target = changes.Count == 1 ? changes[0].Actor.HistoryName
                    : $"{changes.Count} actors [{ActorProxy.HistoryLevels(changes.Select(change => change.Actor))}]";
                UndoHistory.Push(new MultiTransformAction(changes, align ? $"Align {target} to the floor" : $"Snap {target} to the floor"));
            }
        }
        StatusBar_LeftMostText.Text = missed == 0
            ? changes.Count == 0 ? "Already on the floor." : $"Snapped {Count(changes.Count)} to the floor."
            : $"{(changes.Count > 0 ? $"Snapped {Count(changes.Count)} to the floor. " : "")}No floor was found under {Count(missed)}.";
    }

    private static string Count(int actors) => actors == 1 ? "1 actor" : $"{actors} actors";

    private static float Bottom(BoxSphereBounds bounds) => bounds.Origin.Z - bounds.BoxExtent.Z;

    private static bool IsSolid(ActorProxy actor) => actor is not (ILightProxy or SplineActorProxy or DecalActorProxy) && SolidComponents(actor).Any();

    private static IEnumerable<PrimitiveComponentProxy> SolidComponents(ActorProxy actor) =>
        actor.Components.Where(c => c is MeshComponentProxy { HasPreviewMesh: true } or BrushComponentProxy);

    //what of an actor rests on the floor: its meshes or its volume, or for one that's only a place (a light, a marker), its location
    private static BoxSphereBounds SolidBounds(ActorProxy actor)
    {
        if (!IsSolid(actor)) return new BoxSphereBounds { Origin = actor.Location };
        return SolidComponents(actor).Select(c => c.GetBounds()).Aggregate((a, b) => a.Union(b));
    }

    private static HashSet<MeshStaticLighting> OwnGeometry(ActorProxy actor) =>
        [.. actor.Components.OfType<MeshComponentProxy>().Select(c => c.GeometryOwner).Where(owner => owner is not null)];

    private bool DropToFloor(ActorProxy actor)
    {
        BoxSphereBounds bounds = SolidBounds(actor);
        var own = OwnGeometry(actor);
        // From its middle, so one sunk into the floor comes up onto it. It rests on the highest floor under it, as on a step's edge
        // (not at its bounds' very corners, which a rotated or round mesh doesn't reach)
        const float inset = 0.6f;
        float? floor = null;
        bool isPoint = bounds.BoxExtent.X <= 0 && bounds.BoxExtent.Y <= 0;
        for (int x = -1; x <= 1; x++)
        {
            for (int y = -1; y <= 1; y++)
            {
                if (isPoint && (x != 0 || y != 0)) continue;
                Vector3 from = bounds.Origin + new Vector3(x * inset * bounds.BoxExtent.X, y * inset * bounds.BoxExtent.Y, 1);
                if (RenderContext.FloorBelow(from, own) is { } hit) floor = MathF.Max(floor ?? float.MinValue, hit.Point.Z);
            }
        }
        if (floor is not { } height) return false;
        float move = height - Bottom(bounds);
        //(as near as the floor's height is known)
        if (MathF.Abs(move) > 0.05f) actor.Location = actor.Location with { Z = actor.Location.Z + move };
        return true;
    }

    private bool StandOnFloor(ActorProxy actor)
    {
        actor.Rotation = new Rotator(0, actor.Rotation.Yaw, 0);
        BoxSphereBounds bounds = SolidBounds(actor);
        if (RenderContext.FloorBelow(bounds.Origin + Vector3.UnitZ, OwnGeometry(actor)) is not var (floor, normal)) return false;
        // Upright on the floor under its middle, then tilted about that point
        actor.Location = actor.Location with { Z = actor.Location.Z + floor.Z - Bottom(bounds) };
        Vector3 axis = Vector3.Cross(Vector3.UnitZ, normal);
        if (axis.Length() > 1e-4f)
        {
            var tilt = Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(Math.Clamp(normal.Z, -1f, 1f)));
            actor.RestoreTransform(MultiTransformMath.RotateAroundPivot(actor.SnapshotTransform(), floor, tilt));
        }
        return true;
    }

    #endregion

    #region Selecting

    private void ViewportActorsBoxed(IReadOnlyList<ActorProxy> actors, bool add)
    {
        ShowSelectionInOutliner(add ? [.. SelectedActors.Except(actors), .. actors] : actors, recordHistory: true);
        StatusBar_LeftMostText.Text = actors.Count == 0 ? "Nothing is wholly inside the box." : $"{Count(actors.Count)} in the box.";
    }

    //(not the BSP or terrain, which selecting everything else would drag along)
    private IEnumerable<ActorProxy> SelectableActors => Actors.Where(a => a.CanEditTransform && a is not TerrainProxy && RenderContext.IsActorVisible(a));

    /// <summary>Selects every visible actor that shares one of the selected actors' <paramref name="keysOf"/>. The active actor stays the active one</summary>
    private void SelectMatching(Func<ActorProxy, IEnumerable<string>> keysOf, string what)
    {
        var selected = SelectedActors.ToArray();
        ActorProxy[] matches;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var keys = selected.SelectMany(keysOf).Where(key => key is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
            matches = keys.Count == 0 ? null : SelectableActors.Except(selected).Where(a => keysOf(a).Any(key => key is not null && keys.Contains(key))).ToArray();
        }
        finally { Mouse.OverrideCursor = null; }
        if (matches is null)
        {
            StatusBar_LeftMostText.Text = $"The selection has no {what} to match.";
            return;
        }
        if (matches.Length > 0) ShowSelectionInOutliner([.. matches, .. selected], recordHistory: true);
        StatusBar_LeftMostText.Text = matches.Length == 0 ? $"No other visible actor has the same {what}." : $"Selected {Count(matches.Length)} more with the same {what}.";
    }

    private static IEnumerable<string> MeshKeys(ActorProxy actor) => actor.Components.OfType<MeshComponentProxy>().Where(c => c.HasPreviewMesh).Select(MeshKey);

    private static string MeshKey(MeshComponentProxy component)
    {
        if (component is StaticMeshComponentProxy mesh)
        {
            //(one that can't be referred to is told by its name)
            try
            {
                if ((mesh.ChosenMesh ?? mesh.OwnMesh)?.InstancedFullPath is { } path) return path;
            }
            catch (InvalidOperationException) { }
        }
        return component.MeshName;
    }

    private static IEnumerable<string> MaterialKeys(ActorProxy actor) => actor.Components.OfType<MeshComponentProxy>().Where(c => c.HasPreviewMesh)
        .SelectMany(c => c.MaterialSlots).Where(slot => !slot.IsExtra).Select(slot => slot.Material?.InstancedFullPath);

    private void InvertSelection()
    {
        var selected = SelectedActors.ToHashSet();
        ShowSelectionInOutliner([.. SelectableActors.Where(a => !selected.Contains(a))], recordHistory: true);
    }

    #endregion

    #region Hiding

    private void HideSelected()
    {
        int count = SelectionCount;
        RenderContext.HideActors(SelectedActors);
        //(a selected actor is always drawn)
        ClearSelection();
        OnHiddenActorsChanged($"Hid {Count(count)}. Ctrl+H shows hidden actors again.");
    }

    private void HideUnselected()
    {
        RenderContext.HideActors(Actors.Where(a => a.HasSpatialRepresentation && !RenderContext.IsActorSelected(a)));
        OnHiddenActorsChanged("Hid everything that isn't selected. Ctrl+H shows it again.");
    }

    private void UnhideAll()
    {
        RenderContext.ShowHiddenActors();
        OnHiddenActorsChanged("Showing the actors that were hidden.");
    }

    private void OnHiddenActorsChanged(string status)
    {
        StatusBar_LeftMostText.Text = status;
        RefreshCommandStates();
    }

    #endregion

    #region Camera bookmarks

    //they're kept with the open files' recent set
    private RecentFileSet BookmarkSet => IsBakePreview || OpenFiles.Count == 0 ? null : FindRecentSet(OpenFiles[0].FilePath);

    private void SetBookmark(int number)
    {
        if (BookmarkSet is not { } set) return;
        (Vector3 position, float pitch, float yaw) = RenderContext.Camera.PerspectiveView;
        (set.Bookmarks ??= [])[number] = new RecentCameraView { X = position.X, Y = position.Y, Z = position.Z, Pitch = pitch, Yaw = yaw };
        SaveRecentSets();
        StatusBar_LeftMostText.Text = $"Saved camera bookmark {number}. Press {number} to return to it.";
    }

    private void GoToBookmark(int number)
    {
        if (BookmarkSet?.Bookmarks?.GetValueOrDefault(number) is not { } view)
        {
            StatusBar_LeftMostText.Text = $"There's no camera bookmark {number}. Ctrl+{number} saves one.";
            return;
        }
        PlaceCamera(new Vector3(view.X, view.Y, view.Z), view.Pitch, view.Yaw);
        StatusBar_LeftMostText.Text = $"Camera bookmark {number}.";
    }

    private void BookmarksMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        //(a submenu's own opening comes up through here too)
        if (e.OriginalSource != sender || sender is not MenuItem menu) return;
        menu.Items.Clear();
        var bookmarks = BookmarkSet?.Bookmarks;
        for (int i = 1; i <= 9; i++)
        {
            int number = i;
            bool saved = bookmarks?.ContainsKey(number) == true;
            var go = new MenuItem { Header = saved ? $"Go to Bookmark {number}" : $"Bookmark {number} (Ctrl+{number} saves it)", InputGestureText = $"{number}", IsEnabled = saved };
            go.Click += (_, _) => GoToBookmark(number);
            menu.Items.Add(go);
        }
    }

    #endregion
}
