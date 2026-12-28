using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorer.Tools.PathfindingEditor
{
    /// <summary>
    /// Creates PathNodes that are fully set up and linked, for drawing paths directly on the map. No UI code in here.
    /// </summary>
    public static class PathDrawing
    {
        /// <summary>UE3 never builds links longer than 1200 units. Longer gaps get extra nodes put in them.</summary>
        public const float MaxLinkLength = 1000f;
        public const float MinLinkLength = 30f;

        /// <summary>
        /// Size given to drawn links. ME1's smallest shipped links are 40x100 (BioScout's 'Common' size). The others use the editor's existing Mook size.
        /// </summary>
        public static (int radius, int height) GetLinkSize(MEGame game) => game.IsGame1() ? (40, 100) : (34, 90);

        public static bool IsNavNode(ExportEntry export) => export?.GetProperty<StructProperty>("NavGuid") != null;

        /// <summary>
        /// Adds a node at the target position, linked both ways to <paramref name="from"/>. Returns every node that was made, in order, ending at the target.
        /// </summary>
        public static List<ExportEntry> ExtendPath(ExportEntry from, Vector3 target)
        {
            var newNodes = new List<ExportEntry>();
            ExportEntry previous = from;
            foreach (Vector3 point in GetStops(GetLocation(from), target))
            {
                ExportEntry node = CreateNode(previous, point);
                LinkBothWays(previous, node);
                newNodes.Add(node);
                previous = node;
            }
            return newNodes;
        }

        /// <summary>
        /// Links <paramref name="from"/> to an existing node both ways, adding nodes between them if they are far apart. Returns the nodes that were made.
        /// </summary>
        public static List<ExportEntry> ConnectPath(ExportEntry from, ExportEntry to)
        {
            Vector3[] stops = GetStops(GetLocation(from), GetLocation(to));
            List<ExportEntry> newNodes = stops.Length > 1 ? ExtendPath(from, stops[^2]) : [];
            LinkBothWays(newNodes.Count > 0 ? newNodes[^1] : from, to);
            return newNodes;
        }

        /// <summary>
        /// Slopes the drawn nodes evenly from the height of <paramref name="start"/> to the height of <paramref name="end"/>, then updates their links.
        /// </summary>
        public static void SlopeHeights(ExportEntry start, IReadOnlyList<ExportEntry> drawn, ExportEntry end)
        {
            Vector3[] points = [GetLocation(start), .. drawn.Select(GetLocation), GetLocation(end)];
            var lengths = new float[points.Length];
            for (int i = 1; i < points.Length; i++)
            {
                lengths[i] = lengths[i - 1] + Vector2.Distance(new Vector2(points[i - 1].X, points[i - 1].Y), new Vector2(points[i].X, points[i].Y));
            }
            if (lengths[^1] <= 0) return;

            for (int i = 0; i < drawn.Count; i++)
            {
                Vector3 p = points[i + 1];
                p.Z = float.Lerp(points[0].Z, points[^1].Z, lengths[i + 1] / lengths[^1]);
                drawn[i].WriteProperty(CommonStructs.Vector3Prop(p, "location"));
            }
            foreach (ExportEntry node in drawn.Append(start).Append(end))
            {
                foreach (ExportEntry spec in GetSpecs(node))
                {
                    if (GetSpecEnd(spec) is ExportEntry specEnd)
                    {
                        SetDistanceAndDirection(spec, GetLocation(node), GetLocation(specEnd));
                    }
                }
            }
        }

        /// <summary>
        /// Writes the Distance and Direction the game expects on every ReachSpec.
        /// </summary>
        public static void SetDistanceAndDirection(ExportEntry spec, Vector3 start, Vector3 end)
        {
            Vector3 delta = end - start;
            float distance = delta.Length();
            PropertyCollection props = spec.GetProperties();
            props.AddOrReplaceProp(CommonStructs.Vector3Prop(distance > 0 ? delta / distance : Vector3.Zero, "Direction"));
            props.AddOrReplaceProp(new IntProperty((int)MathF.Round(distance), "Distance"));
            spec.WriteProperties(props);
        }

        public static Vector3 GetLocation(ExportEntry node) => CommonStructs.GetVector3(node, "location", Vector3.Zero);

        private static Vector3[] GetStops(Vector3 start, Vector3 end)
        {
            int count = Math.Max(1, (int)MathF.Ceiling(Vector3.Distance(start, end) / MaxLinkLength));
            return Enumerable.Range(1, count).Select(i => i == count ? end : Vector3.Lerp(start, end, i / (float)count)).ToArray();
        }

        private static ExportEntry CreateNode(ExportEntry previous, Vector3 position)
        {
            IMEPackage pcc = previous.FileRef;
            // Always copy a plain PathNode, as the node being extended might be cover, a door marker, etc.
            ExportEntry template = previous.ClassName == "PathNode" ? previous : FindTemplate(pcc);
            if (template is null)
            {
                throw new InvalidOperationException("This file has no PathNode to copy.");
            }

            ExportEntry node = EntryCloner.CloneTree(template);
            PropertyCollection props = node.GetProperties();
            foreach (string name in new[] { "PathList", "Volumes", "nextNavigationPoint", "nextOrdered", "prevOrdered", "previousPath", "MaxPathSize", "bHasCrossLevelPaths", "bBlocked", "NetworkID" })
            {
                props.RemoveNamedProperty(name);
            }
            props.AddOrReplaceProp(new ArrayProperty<ObjectProperty>("PathList"));
            props.AddOrReplaceProp(CommonStructs.GuidProp(Guid.NewGuid(), "NavGuid"));
            props.AddOrReplaceProp(CommonStructs.Vector3Prop(position, "location"));
            props.AddOrReplaceProp(new NameProperty("PathNode", "Tag")); // Don't copy a tag that Kismet might be looking for
            node.WriteProperties(props);

            // Add to the level, and to the end of its navigation chain
            ExportEntry levelExport = GetLevel(pcc);
            var level = levelExport.GetBinaryData<Level>();
            level.Actors.Add(node.UIndex);
            if (pcc.TryGetUExport(level.NavListEnd, out ExportEntry lastNode))
            {
                lastNode.WriteProperty(new ObjectProperty(node, "nextNavigationPoint"));
            }
            else
            {
                level.NavListStart = node.UIndex;
            }
            level.NavListEnd = node.UIndex;
            levelExport.WriteBinary(level);
            return node;
        }

        private static ExportEntry FindTemplate(IMEPackage pcc) =>
            pcc.Exports.FirstOrDefault(exp => exp.ClassName == "PathNode" && !exp.IsDefaultObject && IsNavNode(exp));

        private static void LinkBothWays(ExportEntry a, ExportEntry b)
        {
            JoinNetworks(a, b);
            Link(a, b);
            Link(b, a);
        }

        private static void Link(ExportEntry from, ExportEntry to)
        {
            // Already linked
            if (GetSpecs(from).Any(existing => GetSpecEnd(existing)?.UIndex == to.UIndex)) return;

            IMEPackage pcc = from.FileRef;
            (int radius, int height) = GetLinkSize(pcc.Game);
            string endName = PathEndName(pcc);
            ExportEntry spec = pcc.CreateExport("ReachSpec", "ReachSpec", GetLevel(pcc));
            spec.WriteProperties(
            [
                new StructProperty($"{endName}Reference", [CommonStructs.GuidProp(Guid.Empty, "Guid"), new ObjectProperty(to, endName)], "End", isImmutable: true),
                new ObjectProperty(from, "Start"),
                new IntProperty(radius, "CollisionRadius"),
                new IntProperty(height, "CollisionHeight"),
                new IntProperty(1, "reachFlags")
            ]);
            SetDistanceAndDirection(spec, GetLocation(from), GetLocation(to));

            var pathList = from.GetProperty<ArrayProperty<ObjectProperty>>("PathList") ?? new ArrayProperty<ObjectProperty>("PathList");
            pathList.Add(new ObjectProperty(spec));
            from.WriteProperty(pathList);

            // The node has to allow at least the size of its links
            StructProperty oldSize = from.GetProperty<StructProperty>("MaxPathSize");
            float nodeRadius = Math.Max(radius, oldSize?.GetProp<FloatProperty>("Radius")?.Value ?? 0);
            float nodeHeight = Math.Max(height, oldSize?.GetProp<FloatProperty>("Height")?.Value ?? 0);
            from.WriteProperty(new StructProperty("Cylinder", [new FloatProperty(nodeRadius, "Radius"), new FloatProperty(nodeHeight, "Height")], "MaxPathSize"));
        }

        /// <summary>
        /// Nodes that can reach each other share a NetworkID. When two separate networks get linked, move everything in the second one to the first one's ID.
        /// </summary>
        private static void JoinNetworks(ExportEntry a, ExportEntry b)
        {
            int? idA = GetNetworkID(a);
            int? idB = GetNetworkID(b);
            if (idA == idB) return;
            if (idA is null)
            {
                a.WriteProperty(new IntProperty(idB.Value, "NetworkID"));
            }
            else if (idB is null)
            {
                b.WriteProperty(new IntProperty(idA.Value, "NetworkID"));
            }
            else
            {
                foreach (ExportEntry node in a.FileRef.Exports.Where(exp => IsNavNode(exp) && GetNetworkID(exp) == idB).ToList())
                {
                    node.WriteProperty(new IntProperty(idA.Value, "NetworkID"));
                }
            }
        }

        // -1 means it isn't in a network
        private static int? GetNetworkID(ExportEntry node) => node.GetProperty<IntProperty>("NetworkID") is { Value: >= 0 } id ? id.Value : null;

        private static IEnumerable<ExportEntry> GetSpecs(ExportEntry node)
        {
            var pathList = node.GetProperty<ArrayProperty<ObjectProperty>>("PathList");
            if (pathList is null) yield break;
            foreach (ObjectProperty prop in pathList)
            {
                if (node.FileRef.TryGetUExport(prop.Value, out ExportEntry spec)) yield return spec;
            }
        }

        private static ExportEntry GetSpecEnd(ExportEntry spec)
        {
            int end = spec.GetProperty<StructProperty>("End")?.GetProp<ObjectProperty>(PathEndName(spec.FileRef))?.Value ?? 0;
            return spec.FileRef.TryGetUExport(end, out ExportEntry node) ? node : null;
        }

        private static ExportEntry GetLevel(IMEPackage pcc) => pcc.Exports.First(exp => exp.ClassName == "Level");

        // Same rule as PathEdUtils.GetReachSpecEndName()
        private static string PathEndName(IMEPackage pcc) => pcc.Game < MEGame.ME3 && pcc.Platform != MEPackage.GamePlatform.PS3 ? "Nav" : "Actor";
    }
}
