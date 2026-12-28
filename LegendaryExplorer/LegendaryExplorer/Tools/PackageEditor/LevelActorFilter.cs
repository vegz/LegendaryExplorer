using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows.Data;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorer.SharedUI;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.PackageEditor
{
    /// <summary>
    /// Filters what Package Editor's tree shows under PersistentLevel. The tree's nodes aren't changed, only which ones are displayed.
    /// </summary>
    public sealed class LevelActorFilter : NotifyPropertyChangedBase
    {
        /// <summary>A class that's in the level, for the list of types</summary>
        public sealed class ActorType(string name, int count, bool isShown, Action<ActorType> changed) : NotifyPropertyChangedBase
        {
            public string Name { get; } = name;
            public int Count { get; } = count;

            private bool _isShown = isShown;
            public bool IsShown
            {
                get => _isShown;
                set
                {
                    if (SetProperty(ref _isShown, value)) changed(this);
                }
            }
        }

        // These are navigation points, but not what anyone means by paths
        private static readonly string[] NotPaths = ["PlayerStart", "BioStartPoint", "PickupFactory", "SFXEnemySpawnPoint"];

        private readonly HashSet<string> hiddenTypes = [];
        private readonly Dictionary<string, bool> pathClasses = new();
        private readonly List<TreeViewEntry> levels = [];
        private readonly List<ICollectionView> views = [];
        private TreeViewEntry revealed;
        private bool isChangingAllTypes;

        /// <summary>
        /// Called when the filter was changed by the user, and <see cref="Refresh"/> should be called
        /// </summary>
        public Action Changed { get; set; }

        public ObservableCollectionExtended<ActorType> Types { get; } = [];

        public bool HasLevel => levels.Count > 0;

        public bool HidePaths
        {
            get => Settings.PackageEditor_HideLevelPaths;
            set
            {
                if (value == Settings.PackageEditor_HideLevelPaths) return;
                Settings.PackageEditor_HideLevelPaths = value;
                OnPropertyChanged(nameof(HidePaths));
                OnChanged();
            }
        }

        private string _text = "";
        /// <summary>Only things with this in their name, class or tag are shown</summary>
        public string Text
        {
            get => _text;
            set
            {
                if (SetProperty(ref _text, value ?? "")) OnChanged();
            }
        }

        public string Summary
        {
            get
            {
                int total = levels.Sum(level => level.Sublinks.Count);
                int shown = levels.Sum(level => level.Sublinks.Count(IsShown));
                return shown == total ? $"{total} in level" : $"{shown} of {total} shown";
            }
        }

        public string TypesText => hiddenTypes.Count == 0 ? "Types..." : $"Types ({hiddenTypes.Count} hidden)...";

        /// <summary>
        /// Starts filtering a newly loaded tree. What's typed and which types are hidden are reset, as they're for the last file.
        /// </summary>
        public void SetTree(IEnumerable<TreeViewEntry> rootNodes)
        {
            Clear();
            foreach (TreeViewEntry level in rootNodes.SelectMany(root => root.FlattenTree()).Where(node => node.Entry is ExportEntry { ClassName: "Level", IsDefaultObject: false }))
            {
                levels.Add(level);
                // This is the view the TreeView itself uses for these nodes
                ICollectionView view = CollectionViewSource.GetDefaultView(level.Sublinks);
                view.Filter = item => item is not TreeViewEntry node || IsShown(node);
                view.CollectionChanged += OnViewChanged;
                views.Add(view);
            }
            OnPropertyChanged(nameof(HasLevel));
            OnPropertyChanged(nameof(Summary));
        }

        public void Clear()
        {
            foreach (ICollectionView view in views)
            {
                view.CollectionChanged -= OnViewChanged;
            }
            views.Clear();
            levels.Clear();
            pathClasses.Clear(); // The next file can be from another game
            hiddenTypes.Clear();
            Types.ClearEx();
            revealed = null;
            _text = "";
            OnPropertyChanged(nameof(Text));
            OnPropertyChanged(nameof(TypesText));
            OnPropertyChanged(nameof(HasLevel));
        }

        /// <summary>
        /// Whether a node is displayed. Everything that isn't directly under PersistentLevel always is.
        /// </summary>
        public bool IsShown(TreeViewEntry node)
        {
            if (node == revealed || node.Entry is not IEntry entry || node.Parent is null || !levels.Contains(node.Parent)) return true;

            string className = entry.ClassName;
            if (hiddenTypes.Contains(className) || HidePaths && IsPath(entry)) return false;

            string text = Text.Trim();
            return text.Length == 0
                   || entry.ObjectName.Instanced.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || className.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || entry is ExportEntry export && export.GetProperty<NameProperty>("Tag") is { } tag && tag.Value.Instanced.Contains(text, StringComparison.OrdinalIgnoreCase);
        }

        private bool IsPath(IEntry entry)
        {
            string className = entry.ClassName;
            if (!pathClasses.TryGetValue(className, out bool isPath))
            {
                isPath = (entry.IsA("NavigationPoint") || entry.IsA("ReachSpec")) && !NotPaths.Any(notPath => entry.IsA(notPath));
                pathClasses[className] = isPath;
            }
            return isPath;
        }

        /// <summary>
        /// Shows a node that's filtered out, as it's about to be selected. The one that was shown like this before is hidden again.
        /// </summary>
        /// <returns>True if it was hidden, and <see cref="Refresh"/> should be called</returns>
        public bool Reveal(TreeViewEntry node)
        {
            for (; node is not null; node = node.Parent)
            {
                if (!IsShown(node))
                {
                    revealed = node;
                    return true;
                }
            }
            return false;
        }

        public void Refresh() => views.ForEach(view => view.Refresh());

        /// <summary>
        /// Counts what's in the level, for the list of types. Paths aren't in it while they're all hidden.
        /// </summary>
        public void UpdateTypes()
        {
            Types.ReplaceAll(levels.SelectMany(level => level.Sublinks)
                .Where(node => node.Entry is not null && !(HidePaths && IsPath(node.Entry)))
                .GroupBy(node => node.Entry.ClassName)
                .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                .Select(group => new ActorType(group.Key, group.Count(), !hiddenTypes.Contains(group.Key), OnTypeChanged)));
        }

        public void ShowAllTypes(bool show)
        {
            isChangingAllTypes = true;
            foreach (ActorType type in Types)
            {
                type.IsShown = show;
            }
            isChangingAllTypes = false;
            OnChanged();
        }

        private void OnTypeChanged(ActorType type)
        {
            if (type.IsShown) hiddenTypes.Remove(type.Name);
            else hiddenTypes.Add(type.Name);
            if (!isChangingAllTypes) OnChanged();
        }

        private void OnChanged()
        {
            revealed = null;
            OnPropertyChanged(nameof(TypesText));
            Changed?.Invoke();
        }

        private void OnViewChanged(object sender, NotifyCollectionChangedEventArgs e) => OnPropertyChanged(nameof(Summary));
    }
}
