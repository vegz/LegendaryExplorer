using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using LegendaryExplorer.Dialogs;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.TLK;
using LegendaryExplorerCore.TLK.ME2ME3;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.PackageEditor.Experiments
{
    /// <summary>
    /// Ports LE1 level files (art, layout, placeables, design) into a new LE2 DLC mod: each file's PersistentLevel and World are ported into a new
    /// LE2 level with the actors LE2 can't use left out (classes LE2 doesn't have, pawns, stages, sequences, and ISACT ambient sound, which LE2
    /// can't play), then the ported materials' shaders are rebuilt for LE2. A persistent level that always loads every ported file is made, so
    /// the whole thing loads with the console's open command. A report of what was kept, left out and what went wrong is written to the mod.
    /// </summary>
    public static class LevelPortLE1ToLE2
    {
        private const string ReportName = "LE1PortReport.txt";

        public static void PortLevelToNewMod(PackageEditorWindow pe)
        {
            var le1Files = MELoadedFiles.GetFilesLoadedInGame(MEGame.LE1);
            var le2Classes = GlobalUnrealObjectInfo.GetClasses(MEGame.LE2);

            var prefix = PromptDialog.Prompt(pe, "LE1 level to port: the file name prefix of its files (for example BIOA_STA70).", "Port LE1 level to LE2", "BIOA_STA70");
            if (string.IsNullOrWhiteSpace(prefix)) return;
            prefix = prefix.Trim();

            // Its level files. Localized files are conversations and text, the QA file is a test level, and SND is the ISACT ambience LE2 can't play
            var candidates = le1Files.Keys
                .Where(f => f.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase) && f.EndsWith(".pcc", StringComparison.OrdinalIgnoreCase))
                .Where(f => !f.Contains("_LOC_", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            if (candidates.Count == 0)
            {
                MessageBox.Show(pe, $"No LE1 files start with {prefix}_.", "Port LE1 level to LE2");
                return;
            }

            // Art, layout and placeables are the level itself, and the base design files hold its doors and usables. Design files named for a
            // story moment (02captain, 02council...) are that moment's own actors, which overlap the base level's, so they start unticked
            static bool IsDefault(string file)
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (Regex.IsMatch(name, @"_(ART|LAY|PLC)$", RegexOptions.IgnoreCase)) return true;
                return Regex.IsMatch(name, @"_\d+[A-Z]?_DSG$", RegexOptions.IgnoreCase);
            }
            var picker = new CheckedListDialog(candidates.Select(f => new CheckedListItem { DisplayName = $"{f}    ({le1Files[f]})", IsSelected = IsDefault(f), Tag = f }),
                "Port LE1 level to LE2", "Files to port. Each becomes a level of the same name in the new mod, always loaded with the others.", pe);
            if (picker.ShowDialog() != true) return;
            var files = picker.GetSelectedItems().Select(i => (string)i.Tag).ToList();
            if (files.Count == 0) return;

            var modName = PromptDialog.Prompt(pe, "Name of the new LE2 DLC mod folder.", "Port LE1 level to LE2", "DLC_MOD_" + prefix.Replace("BIOA_", "", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(modName)) return;
            modName = modName.Trim();
            if (!modName.StartsWith("DLC_MOD_", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(pe, "An LE2 mod folder's name must start with DLC_MOD_.", "Port LE1 level to LE2");
                return;
            }
            var persistentName = PromptDialog.Prompt(pe, "Name of the persistent level that loads the ported files. You load it in game with the console: open <name>.",
                "Port LE1 level to LE2", "BioP_" + prefix.Replace("BIOA_", "", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(persistentName)) return;
            persistentName = persistentName.Trim();

            var rebuild = MessageBox.Show(pe, "Rebuild the ported materials' shaders for LE2?\n\nYes: they look right, but compiling can take a long time.\n" +
                                              "No: much faster; every material draws as LE2's default (checkered) material until rebuilt. Good for a first look at the geometry.",
                "Port LE1 level to LE2", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (rebuild == MessageBoxResult.Cancel) return;

            string modFolder = Path.Combine(LE2Directory.DLCPath, modName);
            string cooked = Path.Combine(modFolder, "CookedPCConsole");
            if (Directory.Exists(modFolder) && MessageBox.Show(pe, $"{modFolder} already exists. Files of the same name in it will be overwritten. Continue?",
                    "Port LE1 level to LE2", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            Directory.CreateDirectory(cooked);

            ObjectInstanceDB donors = null;
            string dbPath = AppDirectories.GetObjectDatabasePath(MEGame.LE2);
            if (File.Exists(dbPath))
            {
                using var fs = File.OpenRead(dbPath);
                donors = ObjectInstanceDB.Deserialize(MEGame.LE2, fs);
            }

            var report = new StringBuilder();
            report.AppendLine($"LE1 -> LE2 level port: {prefix} into {modName}, {DateTime.Now}");
            report.AppendLine(donors == null ? "No LE2 object database: ported without donors." : "Ported with LE2 donors.");
            report.AppendLine();

            var ported = new List<string>();
            foreach (var file in files)
            {
                string destPath = Path.Combine(cooked, file);
                report.AppendLine($"===== {file} ({le1Files[file]})");
                try
                {
                    PortFile(pe, le1Files[file], destPath, le2Classes, donors, rebuild == MessageBoxResult.Yes, report);
                    ported.Add(Path.GetFileNameWithoutExtension(file));
                }
                catch (Exception e)
                {
                    report.AppendLine($"FAILED: {e}");
                }
                report.AppendLine();
            }

            try
            {
                MakePersistentLevel(Path.Combine(cooked, persistentName + ".pcc"), ported, le2Classes, report);
                MakeModFiles(modName, modFolder, cooked, report);
            }
            catch (Exception e)
            {
                report.AppendLine($"FAILED making the mod's persistent level or mod files: {e}");
            }

            string reportPath = Path.Combine(modFolder, ReportName);
            File.WriteAllText(reportPath, report.ToString());
            MessageBox.Show(pe, $"Ported {ported.Count} of {files.Count} files into {modFolder}.\n\nIn game: open {persistentName}\n" +
                                $"(Mod Manager's AutoTOC needs to run first, so the game finds the new files.)\n\nThe report is in {reportPath}.",
                "Port LE1 level to LE2");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(reportPath) { UseShellExecute = true });
        }

        /// <summary>Why LE2 can't use <paramref name="entry"/>, an LE1 object a level holds or refers to, or null if it can</summary>
        private static string Unportable(IEntry entry, Dictionary<string, ClassInfo> le2Classes)
        {
            if (!le2Classes.ContainsKey(entry.ClassName)) return "class not in LE2";
            if (entry.IsA("SequenceObject")) return "sequence";
            if (entry.ClassName.Contains("Sound", StringComparison.OrdinalIgnoreCase)) return "ISACT sound (redo in Wwise)";
            if (entry.IsA("Pawn") || entry.IsA("Controller")) return "pawn";
            if (entry.IsA("BioStage")) return "conversation stage";
            if (entry.IsA("PrefabInstance")) return "prefab instance";
            if (entry.ClassName.StartsWith("Bio", StringComparison.Ordinal) && !entry.IsA("WorldInfo") && entry.IsA("Actor")) return "Bio actor (left out)";
            return null;
        }

        private static bool IsSound(IEntry e) => e != null && (e.ClassName.StartsWith("Sound", StringComparison.Ordinal) ||
                                                              e.ClassName.StartsWith("BioSound", StringComparison.Ordinal));

        /// <summary>Clears the references in <paramref name="props"/>, and the structs and arrays in it, to sounds; how many</summary>
        private static int StripSounds(IMEPackage pcc, PropertyCollection props)
        {
            int n = 0;
            foreach (var prop in props)
            {
                switch (prop)
                {
                    case ObjectProperty op when op.Value != 0 && IsSound(pcc.GetEntry(op.Value)):
                        op.Value = 0;
                        n++;
                        break;
                    case StructProperty sp:
                        n += StripSounds(pcc, sp.Properties);
                        break;
                    case ArrayProperty<ObjectProperty> ao:
                        foreach (var item in ao)
                        {
                            if (item.Value == 0 || !IsSound(pcc.GetEntry(item.Value))) continue;
                            item.Value = 0;
                            n++;
                        }
                        break;
                    case ArrayProperty<StructProperty> asp:
                        foreach (var item in asp) n += StripSounds(pcc, item.Properties);
                        break;
                }
            }
            return n;
        }

        private static void PortFile(Window owner, string sourcePath, string destPath, Dictionary<string, ClassInfo> le2Classes, ObjectInstanceDB donors,
            bool rebuildShaders, StringBuilder report)
        {
            // A copy of its own, not the editors' shared one: the level is trimmed in memory before it's ported
            using var src = MEPackageHandler.OpenMEPackage(sourcePath, forceLoadFromDisk: true);
            var srcLevelExp = src.FindExport("TheWorld.PersistentLevel") ?? throw new InvalidDataException("No TheWorld.PersistentLevel.");
            var srcWorldExp = src.FindExport("TheWorld") ?? throw new InvalidDataException("No TheWorld.");

            var kept = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var dropped = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var starts = new List<string>();

            var level = ObjectBinary.From<Level>(srcLevelExp);
            level.Actors.RemoveAll(u =>
            {
                if (u == 0) return false; // (deleted actors' slots)
                var entry = src.GetEntry(u);
                if (entry == null) return true;
                if (entry.ClassName.Contains("Start", StringComparison.OrdinalIgnoreCase) && entry is ExportEntry startExp)
                {
                    string at = "?";
                    if (startExp.GetProperty<StructProperty>("Location") is { } l)
                        at = $"{l.GetProp<FloatProperty>("X")?.Value}, {l.GetProp<FloatProperty>("Y")?.Value}, {l.GetProp<FloatProperty>("Z")?.Value}";
                    starts.Add($"{entry.ClassName} {entry.ObjectName.Instanced} at {at}");
                }
                var why = Unportable(entry, le2Classes);
                var counts = why == null ? kept : dropped;
                string key = why == null ? entry.ClassName : $"{entry.ClassName} ({why})";
                counts[key] = counts.TryGetValue(key, out int n) ? n + 1 : 1;
                return why != null;
            });
            level.GameSequences = [];
            // Texture streaming hints: LE1 textures, some of which (LE1CP's) don't resolve when ported. Without them the game streams by distance
            level.TextureToInstancesMap.Clear();
            level.ForceStreamTextures.Clear();
            srcLevelExp.WriteBinary(level);

            var world = ObjectBinary.From<World>(srcWorldExp);
            world.ExtraReferencedObjects = world.ExtraReferencedObjects.Where(u => u != 0 && src.GetEntry(u) is { } e && Unportable(e, le2Classes) == null).ToArray();
            srcWorldExp.WriteBinary(world);

            if (src.Exports.FirstOrDefault(x => x.ClassName == "BioWorldInfo") is { } bwi)
            {
                bwi.RemoveProperty("ClientDestroyedActorContent");
                if (bwi.GetProperty<ArrayProperty<ObjectProperty>>("m_AutoPersistentObjects") is { } autoPersist)
                {
                    bwi.WriteProperty(new ArrayProperty<ObjectProperty>(
                        autoPersist.Where(x => x.Value != 0 && src.GetEntry(x.Value) is { } e && Unportable(e, le2Classes) == null), "m_AutoPersistentObjects"));
                }
            }
            // LE1 sounds are ISACT, whose data LE2 can't load (it fails the whole level), so nothing may bring one over: doors, usables and
            // movers refer to theirs. They're redone in Wwise
            int soundRefs = 0;
            foreach (var exp in src.Exports)
            {
                if (IsSound(exp)) continue;
                var props = exp.GetProperties();
                int n = StripSounds(src, props);
                if (n == 0) continue;
                exp.WriteProperties(props);
                soundRefs += n;
            }
            report.AppendLine($"LE1 sound references cut: {soundRefs}.");
            // LE1 keeps an actor's type on its behavior (BioActorBehavior.m_oActorType), which LE2 doesn't have: LE2 reads it from the actor
            // (Actor.ActorType), and a placeable with none fails its starting state
            int actorTypesMoved = 0;
            foreach (var actor in src.Exports.Where(x => x.IsA("BioArtPlaceable")))
            {
                if (actor.GetProperty<ObjectProperty>("m_oBehavior") is not { Value: not 0 } behaviorRef ||
                    src.GetEntry(behaviorRef.Value) is not ExportEntry behavior ||
                    behavior.GetProperty<ObjectProperty>("m_oActorType") is not { Value: not 0 } typeRef ||
                    src.GetEntry(typeRef.Value) is not { } actorType || !le2Classes.ContainsKey(actorType.ClassName))
                    continue;
                if (actor.GetProperty<ObjectProperty>("ActorType") is { Value: not 0 }) continue;
                actor.WriteProperty(new ObjectProperty(typeRef.Value, "ActorType"));
                actorTypesMoved++;
            }
            report.AppendLine($"Actor types moved from behavior to actor: {actorTypesMoved}.");
            src.FindExport("TheWorld.PersistentLevel.Main_Sequence")?.WriteProperty(new ArrayProperty<ObjectProperty>("SequenceObjects"));
            foreach (var prefab in src.Exports.Where(x => x.ClassName == "Prefab"))
                prefab.RemoveProperty("PrefabSequence"); // (LE1 script)

            MEPackageHandler.CreateEmptyLevel(destPath, MEGame.LE2);
            using var dest = MEPackageHandler.OpenMEPackage(destPath, forceLoadFromDisk: true);
            var destLevelExp = dest.FindExport("TheWorld.PersistentLevel");
            var destWorldExp = dest.FindExport("TheWorld");
            int firstNew = dest.ExportCount;

            var errors = new List<string>();
            using var cache = new PackageCache(); // (disposed after the ports that use it)
            RelinkerOptionsPackage NewPort() => new(cache)
            {
                IsCrossGame = true,
                PortImportsMemorySafe = true,
                TargetGameDonorDB = donors,
                ForceAllowMaterialPorting = rebuildShaders, // (otherwise the relinker reports each material as unshaded, which the report says once)
                ImportExportDependencies = true,
                ErrorOccurredCallback = errors.Add,
            };
            using var levelPort = NewPort();
            using var worldPort = NewPort();
            var results = EntryImporter.ImportAndRelinkEntries(EntryImporter.PortingOption.ReplaceSingularWithRelink, srcLevelExp, dest, destLevelExp, true, levelPort, out _);
            results.AddRange(EntryImporter.ImportAndRelinkEntries(EntryImporter.PortingOption.ReplaceSingularWithRelink, srcWorldExp, dest, destWorldExp, true, worldPort, out _));

            // Native data LEX has no converter for is copied over as it is, which LE2 misreads. LEX converts BioInert's, but not that of the
            // other BioArtPlaceables (BioDoor, BioUseable...), which is the same: LE1's has an object index LE2's doesn't. The rest are listed
            int inertsConverted = 0;
            var rawCopied = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var port in new[] { levelPort, worldPort })
            {
                foreach (var (key, value) in port.CrossPackageMap)
                {
                    if (key is not ExportEntry s || value is not ExportEntry d || s.propsEnd() == s.DataSize) continue;
                    if (ObjectBinary.From(s) != null) continue; // (converted)
                    if (s.IsA("BioArtPlaceable")) // (BioInert, BioDoor, BioUseable...: the same native data, BioArtPlaceable's)
                    {
                        if (d.IsA("BioArtPlaceable")) d.WriteBinary(ObjectBinary.From<BioInert>(s));
                        else d.WriteBinary(Array.Empty<byte>());
                        inertsConverted++;
                    }
                    else rawCopied[s.ClassName] = rawCopied.TryGetValue(s.ClassName, out int n) ? n + 1 : 1;
                }
            }
            report.AppendLine($"BioArtPlaceables' native data converted to LE2: {inertsConverted}.");
            if (rawCopied.Count > 0)
            {
                report.AppendLine("Native data copied unconverted (LE2 may misread it):");
                foreach (var (c, n) in rawCopied) report.AppendLine($"    {n,5}  {c}");
            }

            report.AppendLine($"Actors kept ({kept.Values.Sum()}):");
            foreach (var (c, n) in kept) report.AppendLine($"    {n,5}  {c}");
            report.AppendLine($"Actors left out ({dropped.Values.Sum()}):");
            foreach (var (c, n) in dropped) report.AppendLine($"    {n,5}  {c}");
            if (starts.Count > 0)
            {
                report.AppendLine("Start points:");
                foreach (var s in starts) report.AppendLine($"    {s}");
            }

            int materials = 0, rebuilt = 0;
            if (rebuildShaders)
            {
                var made = dest.Exports.Skip(firstNew).Append(destLevelExp).Append(destWorldExp).ToList();
                foreach (var port in new[] { levelPort, worldPort })
                {
                    if (CrossGameMaterialRebuild.Find(dest, port, made) is not { } shaderRebuild) continue;
                    using (shaderRebuild)
                    {
                        materials += shaderRebuild.Count;
                        try
                        {
                            ShaderBuildDialog.Run(owner, $"Rebuilding materials ported into {Path.GetFileName(destPath)}", shaderRebuild.RunAsync);
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            errors.Add($"Rebuilding ported materials stopped: {e.Message}");
                        }
                        rebuilt += shaderRebuild.Outcomes.Count(o => o.Problem == null);
                        foreach (var (p, problem) in shaderRebuild.Outcomes.Where(o => o.Problem != null))
                            errors.Add($"Shaders not rebuilt: {p.InstancedFullPath}: {problem}");
                        foreach (var p in shaderRebuild.Unreached)
                            errors.Add($"Shaders not rebuilt: {p.InstancedFullPath}: the rebuild stopped before reaching it.");
                    }
                }
                report.AppendLine($"Materials, instances and terrains rebuilt for LE2: {rebuilt} of {materials}.");
            }
            else
            {
                report.AppendLine("Material shaders not rebuilt (chosen): materials draw as LE2's default material.");
            }

            var problems = errors.Concat(results.Select(r => r.Message)).Where(m => !string.IsNullOrWhiteSpace(m))
                .Where(m => rebuildShaders || !m.StartsWith("Materials ported from", StringComparison.Ordinal)).ToList();
            report.AppendLine($"Porting issues ({problems.Count}):");
            foreach (var p in problems) report.AppendLine($"    {p}");

            dest.Save();
        }

        /// <summary>A persistent level whose WorldInfo always loads <paramref name="levels"/></summary>
        private static void MakePersistentLevel(string path, List<string> levels, Dictionary<string, ClassInfo> le2Classes, StringBuilder report)
        {
            // LevelStreamingAlwaysLoaded loads and shows its level with the persistent one, with no script. LevelStreamingKismet needs a sequence to load it
            string streamingClass = le2Classes.ContainsKey("LevelStreamingAlwaysLoaded") ? "LevelStreamingAlwaysLoaded" : "LevelStreamingKismet";
            MEPackageHandler.CreateEmptyLevel(path, MEGame.LE2);
            using var pcc = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
            var theWorld = pcc.FindExport("TheWorld");
            var worldInfo = pcc.Exports.First(x => x.IsA("WorldInfo") && x.Parent?.ClassName == "Level");
            var classEntry = pcc.GetEntryOrAddImport($"Engine.{streamingClass}", "Class");
            var streamingLevels = new ArrayProperty<ObjectProperty>("StreamingLevels");
            int i = 1;
            foreach (var level in levels)
            {
                var props = new PropertyCollection { new NameProperty(level, "PackageName") };
                if (streamingClass == "LevelStreamingKismet")
                {
                    props.Add(new BoolProperty(true, "bShouldBeLoaded"));
                    props.Add(new BoolProperty(true, "bShouldBeVisible"));
                }
                var exp = new ExportEntry(pcc, theWorld, new NameReference(streamingClass, i++), properties: props) { Class = classEntry };
                pcc.AddExport(exp);
                streamingLevels.Add(new ObjectProperty(exp.UIndex));
            }
            worldInfo.WriteProperty(streamingLevels);
            pcc.Save();
            report.AppendLine($"Persistent level {Path.GetFileName(path)}: {levels.Count} levels streamed with {streamingClass}.");
        }

        /// <summary>Mount.dlc, BIOEngine.ini and the TLK with the mod's name, with a mount priority and DLC module number no other mod uses</summary>
        private static void MakeModFiles(string modName, string modFolder, string cooked, StringBuilder report)
        {
            var mounts = MELoadedFiles.GetDLCNamesWithMounts(MEGame.LE2);
            int priority = mounts.Where(m => !m.Key.Equals(modName, StringComparison.OrdinalIgnoreCase)).Select(m => m.Value).DefaultIfEmpty(1000).Max() + 1;

            // [Engine.DLCModules] numbers in use
            var moduleIds = new HashSet<int>();
            foreach (var ini in Directory.EnumerateFiles(LE2Directory.DLCPath, "BIOEngine.ini", SearchOption.AllDirectories))
            {
                if (ini.StartsWith(modFolder, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (Match m in Regex.Matches(File.ReadAllText(ini), @"^\s*DLC_\w+\s*=\s*(\d+)", RegexOptions.Multiline))
                    moduleIds.Add(int.Parse(m.Groups[1].Value));
            }
            int moduleId = 7700;
            while (moduleIds.Contains(moduleId)) moduleId++;
            int nameStrRef = 7_700_000 + moduleId;
            string humanName = modName.Substring("DLC_MOD_".Length) + " (ported from LE1)";

            new MountFile
            {
                Game = MEGame.LE2,
                MountPriority = priority,
                TLKID = nameStrRef,
                MountFlags = new MountFlag(0, true),
                ME2Only_DLCFolderName = modName,
                ME2Only_DLCHumanName = humanName,
            }.WriteMountFile(Path.Combine(cooked, "Mount.dlc"));

            File.WriteAllText(Path.Combine(cooked, "BIOEngine.ini"),
                $"[Core.System]\r\n!CookPaths=CLEAR\r\n+SeekFreePCPaths=..\\BIOGame\\DLC\\{modName}\\CookedPC\r\n\r\n" +
                $"[Engine.DLCModules]\r\n{modName}={moduleId}\r\n\r\n[DLCInfo]\r\nVersion=0\r\nFlags=0\r\nName={nameStrRef}\r\n");

            foreach (var lang in new[] { "INT", "DEU", "ESN", "FRA", "ITA", "JPN", "POL", "RUS" })
                HuffmanCompression.SaveToTlkFile(Path.Combine(cooked, $"DLC_{moduleId}_{lang}.tlk"), [new TLKStringRef(nameStrRef, humanName)]);

            report.AppendLine($"Mod files: mount priority {priority}, DLC module {moduleId}, name string {nameStrRef}.");
        }
    }
}
