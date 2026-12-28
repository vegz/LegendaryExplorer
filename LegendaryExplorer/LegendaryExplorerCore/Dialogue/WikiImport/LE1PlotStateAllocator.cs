using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.PlotDatabase;

namespace LegendaryExplorerCore.Dialogue.WikiImport
{
    /// <summary>
    /// Gives an imported conversation's context bools (see <see cref="ConversationGraph.MergeContextWheels"/>) a plot bool and the two
    /// plot transitions that set it true and false, added to an LE1 DLC mod's own StateTransitionMap (the one its AutoLoad.ini names).
    /// IDs are picked above every one the plot databases (base game and mods) and the installed mods' state transition maps use. What
    /// was handed out is kept in WikiImportPlot.json in the mod's folder, so importing the same conversation again reuses the same IDs.
    /// The plot manager package is backed up (.bak) before it's first changed.
    /// </summary>
    public sealed class LE1PlotStateAllocator
    {
        public record ContextPlot(int Bool, int SetTrue, int SetFalse, int[] Clears = null);

        private const string RecordFileName = "WikiImportPlot.json";

        /// <summary>The mod used when the output isn't saved in one and none has been used before</summary>
        public static string DefaultModName { get; set; } = "DLC_MOD_GlobalPlot1";
        private const int BoolElementType = 0;

        /// <summary>The mod's folder (DLC_MOD_...)</summary>
        public string ModFolder { get; }

        private readonly string mapPackagePath;
        private readonly string mapObjectName;
        private readonly Dictionary<string, ContextPlot> record;
        private int nextBool, nextTransition;

        private LE1PlotStateAllocator(string modFolder, string packagePath, string objectName, Dictionary<string, ContextPlot> record)
        {
            ModFolder = modFolder;
            mapPackagePath = packagePath;
            mapObjectName = objectName;
            this.record = record;
        }

        /// <summary>
        /// The allocator for the LE1 mod that holds <paramref name="outputPath"/>, else the only installed LE1 mod with its own
        /// StateTransitionMap. Null, with why, if there's no such mod or more than one to choose from.
        /// </summary>
        public static LE1PlotStateAllocator Find(string outputPath, out string why)
        {
            why = null;
            var mods = new List<(string folder, string package, string obj)>();
            string dlcPath = null;
            try { dlcPath = LE1Directory.DLCPath; } catch { /* not installed */ }

            // The mod the output is in
            for (var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath)); dir != null; dir = Path.GetDirectoryName(dir))
            {
                if (MapOf(dir) is { } own)
                {
                    mods.Add((dir, own.package, own.obj));
                    break;
                }
            }
            if (mods.Count == 0 && dlcPath != null && Directory.Exists(dlcPath))
            {
                foreach (var dir in Directory.GetDirectories(dlcPath).Where(d => Path.GetFileName(d).StartsWith("DLC_MOD_", StringComparison.OrdinalIgnoreCase)))
                {
                    if (MapOf(dir) is { } map) mods.Add((dir, map.package, map.obj));
                }
                // Many mods have their own map: the one this importer used before, else the default one
                if (mods.Count > 1)
                {
                    var chosen = mods.Where(m => File.Exists(Path.Combine(m.folder, RecordFileName))).ToList();
                    if (chosen.Count != 1)
                        chosen = mods.Where(m => Path.GetFileName(m.folder).Equals(DefaultModName, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (chosen.Count == 1) mods = chosen;
                }
            }
            if (mods.Count != 1)
            {
                why = mods.Count == 0
                    ? "no LE1 mod with its own StateTransitionMap (PlotManagerStateTransitionMap1 in AutoLoad.ini) was found"
                    : $"more than one LE1 mod has its own StateTransitionMap ({string.Join(", ", mods.Select(m => Path.GetFileName(m.folder)))}) and {DefaultModName} isn't one of them; save the output inside the one to use";
                return null;
            }
            var (folder, package, obj) = mods[0];
            var record = new Dictionary<string, ContextPlot>();
            string recordPath = Path.Combine(folder, RecordFileName);
            if (File.Exists(recordPath))
            {
                try
                {
                    record = JsonSerializer.Deserialize<Dictionary<string, ContextPlot>>(File.ReadAllText(recordPath)) ?? record;
                }
                catch (Exception)
                {
                    // (unreadable: new IDs)
                }
            }
            var allocator = new LE1PlotStateAllocator(folder, package, obj, record);
            try
            {
                allocator.FindFreeIds(dlcPath);
            }
            catch (Exception e)
            {
                why = $"couldn't read {Path.GetFileName(package)}: {e.Message}";
                return null;
            }
            return allocator;
        }

        /// <summary>The StateTransitionMap a mod's AutoLoad.ini names: its package file and object name</summary>
        private static (string package, string obj)? MapOf(string modFolder)
        {
            string ini = Path.Combine(modFolder, "AutoLoad.ini");
            if (!File.Exists(ini)) return null;
            var m = Regex.Match(File.ReadAllText(ini), @"^\s*PlotManagerStateTransitionMap1\s*=\s*([^.\r\n]+)\.(\S+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            string package = Path.Combine(modFolder, "CookedPCConsole", m.Groups[1].Value.Trim() + ".pcc");
            return File.Exists(package) ? (package, m.Groups[2].Value.Trim()) : null;
        }

        private void FindFreeIds(string dlcPath)
        {
            int maxBool = 0, maxTransition = 0;
            var basegame = PlotDatabases.GetBasegamePlotDatabaseForGame(MEGame.LE1);
            maxBool = Math.Max(maxBool, basegame.Bools.Keys.DefaultIfEmpty(0).Max());
            maxTransition = Math.Max(maxTransition, basegame.Transitions.Keys.DefaultIfEmpty(0).Max());
            foreach (var mod in PlotDatabases.GetModPlotContainerForGame(MEGame.LE1).Mods)
            {
                maxBool = Math.Max(maxBool, mod.Bools.Keys.DefaultIfEmpty(0).Max());
                maxTransition = Math.Max(maxTransition, mod.Transitions.Keys.DefaultIfEmpty(0).Max());
            }
            // Every installed mod's own map (this one's too)
            var maps = new List<(string, string)> { (mapPackagePath, mapObjectName) };
            if (dlcPath != null && Directory.Exists(dlcPath))
            {
                foreach (var dir in Directory.GetDirectories(dlcPath))
                {
                    if (MapOf(dir) is { } map && !map.package.Equals(mapPackagePath, StringComparison.OrdinalIgnoreCase)) maps.Add(map);
                }
            }
            foreach (var (package, obj) in maps)
            {
                using var pcc = MEPackageHandler.OpenMEPackage(package, forceLoadFromDisk: true);
                var export = MapExport(pcc, obj);
                if (export == null) continue;
                foreach (var (id, bools) in ReadMap(export.GetBinaryData()))
                {
                    maxTransition = Math.Max(maxTransition, id);
                    foreach (int b in bools) maxBool = Math.Max(maxBool, b);
                }
            }
            // What this importer handed out before counts as used too
            foreach (var plot in record.Values)
            {
                maxBool = Math.Max(maxBool, plot.Bool);
                maxTransition = Math.Max(maxTransition, Math.Max(plot.SetTrue, plot.SetFalse));
                foreach (int b in plot.Clears ?? Array.Empty<int>()) maxBool = Math.Max(maxBool, b);
            }
            nextBool = maxBool + 1;
            nextTransition = maxTransition + 1;
        }

        private static ExportEntry MapExport(IMEPackage pcc, string objectName) =>
            pcc.Exports.FirstOrDefault(e => e.ClassName is "BioStateEventMap" && e.ObjectName.Instanced == objectName)
            ?? pcc.Exports.FirstOrDefault(e => e.ClassName is "BioStateEventMap" && e.ObjectName.Name == objectName);

        /// <summary>The bool, true transition and false transition for a context, the same ones each time for the same key</summary>
        public ContextPlot For(string key)
        {
            if (record.TryGetValue(key, out var plot)) return plot;
            plot = new ContextPlot(nextBool++, nextTransition, nextTransition + 1);
            nextTransition += 2;
            record[key] = plot;
            return plot;
        }

        /// <summary>
        /// One plot bool per encounter of a conversation (its alternative openings), and for each a transition that sets its bool true
        /// and the others false: the opening runs it, and lines that differ between encounters check the bools. The same IDs again
        /// for the same conversation and number of encounters.
        /// </summary>
        public List<ContextPlot> ForEncounters(string conversation, int count)
        {
            var keys = Enumerable.Range(0, count).Select(k => $"{conversation}@encounter{k + 1}of{count}").ToList();
            if (keys.All(record.ContainsKey)) return keys.Select(k => record[k]).ToList();
            var bools = Enumerable.Range(0, count).Select(_ => nextBool++).ToList();
            var plots = new List<ContextPlot>();
            for (int k = 0; k < count; k++)
            {
                var plot = new ContextPlot(bools[k], nextTransition++, -1, bools.Where((_, j) => j != k).ToArray());
                record[keys[k]] = plot;
                plots.Add(plot);
            }
            return plots;
        }

        /// <summary>
        /// Adds the new transitions to the mod's StateTransitionMap (any of the recorded ones that are missing too) and saves the record.
        /// Returns what it did, for the report.
        /// </summary>
        public string Save()
        {
            using var pcc = MEPackageHandler.OpenMEPackage(mapPackagePath, forceLoadFromDisk: true);
            var export = MapExport(pcc, mapObjectName) ?? throw new InvalidDataException($"{mapObjectName} isn't in {mapPackagePath}");
            byte[] data = export.GetBinaryData();
            var existing = ReadMap(data).Select(e => e.Id).ToHashSet();
            // Recorded transitions missing from the map (the plot manager was replaced since) are put back
            // Each transition: its id and the bools it sets
            var wanted = new List<(int Id, List<(int Bool, bool Value)> Sets)>();
            foreach (var p in record.Values)
            {
                if (p.SetTrue >= 0)
                    wanted.Add((p.SetTrue, new[] { (p.Bool, true) }.Concat((p.Clears ?? Array.Empty<int>()).Select(b => (b, false))).ToList()));
                if (p.SetFalse >= 0)
                    wanted.Add((p.SetFalse, new List<(int, bool)> { (p.Bool, false) }));
            }
            wanted = wanted.GroupBy(w => w.Id).Select(g => g.First()).Where(w => !existing.Contains(w.Id)).OrderBy(w => w.Id).ToList();

            if (wanted.Count > 0)
            {
                int instanceVersion = FirstEventVersion(data);
                using var ms = new MemoryStream();
                using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
                {
                    int count = BitConverter.ToInt32(data, 0);
                    w.Write(count + wanted.Count);
                    w.Write(data, 4, data.Length - 4);
                    foreach (var (id, sets) in wanted)
                    {
                        w.Write(id);
                        w.Write(instanceVersion);
                        w.Write(sets.Count); // elements
                        foreach (var (boolId, value) in sets)
                        {
                            w.Write(BoolElementType);
                            w.Write(0); // element instance version
                            w.Write(boolId);
                            w.Write(value ? 1 : 0);
                            w.Write(0); // not from a parameter
                        }
                    }
                }
                string backup = mapPackagePath + ".bak";
                if (!File.Exists(backup)) File.Copy(mapPackagePath, backup);
                export.WriteBinary(ms.ToArray());
                pcc.Save();
            }
            File.WriteAllText(Path.Combine(ModFolder, RecordFileName), JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
            return wanted.Count == 0
                ? $"Plot: {Path.GetFileName(mapPackagePath)} already has every transition the context bools need."
                : $"Plot: added {wanted.Count} transition(s) to {Path.GetFileName(mapPackagePath)} ({mapObjectName}): " +
                  string.Join("; ", wanted.Select(t => $"{t.Id} sets " + string.Join(", ", t.Sets.Select(s => $"bool {s.Bool} {(s.Value ? "true" : "false")}")))) + ". Backup: .bak";
        }

        /// <summary>A state event map's events: id and the global bools they set (bool and substate elements)</summary>
        private static List<(int Id, List<int> Bools)> ReadMap(byte[] data)
        {
            var events = new List<(int, List<int>)>();
            if (data.Length < 4) return events;
            using var r = new BinaryReader(new MemoryStream(data));
            int count = r.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                int id = r.ReadInt32();
                r.ReadInt32(); // instance version
                int elements = r.ReadInt32();
                var bools = new List<int>();
                for (int j = 0; j < elements; j++)
                {
                    int type = r.ReadInt32();
                    r.ReadInt32(); // instance version
                    switch (type)
                    {
                        case 0: // bool: bool, new state, use param
                            bools.Add(r.ReadInt32());
                            r.ReadInt32(); r.ReadInt32();
                            break;
                        case 1: // consequence
                            r.ReadInt32();
                            break;
                        case 2: // float (LE1): float, value, use param, increment
                        case 4: // int: int, value, use param, increment
                            r.ReadInt32(); r.ReadInt32(); r.ReadInt32(); r.ReadInt32();
                            break;
                        case 3: // function: package, flags, class, flags, function, flags, param
                            for (int k = 0; k < 7; k++) r.ReadInt32();
                            break;
                        case 5: // local bool / float / int: tag flags, tag, function flags, function, type, use param, value
                        case 6:
                        case 7:
                            for (int k = 0; k < 7; k++) r.ReadInt32();
                            break;
                        case 8: // substate: bool, new state, use param, parent or, parent, siblings
                            bools.Add(r.ReadInt32());
                            r.ReadInt32(); r.ReadInt32(); r.ReadInt32(); r.ReadInt32();
                            int siblings = r.ReadInt32();
                            for (int k = 0; k < siblings; k++) r.ReadInt32();
                            break;
                        default:
                            throw new InvalidDataException($"unknown state event element type {type}");
                    }
                }
                events.Add((id, bools));
            }
            return events;
        }

        private static int FirstEventVersion(byte[] data) => data.Length >= 12 && BitConverter.ToInt32(data, 0) > 0 ? BitConverter.ToInt32(data, 8) : 0;
    }
}
