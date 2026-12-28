using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Textures;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.Classes;
using FGuid = LegendaryExplorerCore.Helpers.FGuid;

namespace LegendaryExplorer.Tools.PackageEditor.Experiments
{
    /// <summary>
    /// Moves textures' package-stored mips into the mod's TFC (Textures_DLC_MOD_X.tfc, next to the package): a port from another game brings
    /// textures with every mip in the package, which makes files huge. All but the smallest 6 mips move, as the game cooks them, compressed as the
    /// game's TFCs are. Mips with the same data are written once, so the copies each ported file has of a texture share one place in the TFC.
    /// Textures that use another TFC (another mod's) have their mips read from it, found in the LE games' BioGame folders, and moved into this
    /// one too, so the mod needs no other mod's TFC.
    /// </summary>
    public static class TextureExternalizer
    {
        private const int PackageStoredMips = 6;

        /// <summary>Where a mip's data is in the TFC</summary>
        private readonly record struct TfcMip(int Offset, int CompressedSize, StorageTypes StorageType);

        private sealed class Run
        {
            public string TfcName;
            public Guid TfcGuid;
            public FileStream Tfc;
            public long StartLength;
            public readonly Dictionary<string, TfcMip> Written = new();
            public int Textures, Mips, Reused, Pulled, Cleared, Recovered;
            // The games' object databases, loaded when first needed (null where there is none)
            public readonly Dictionary<MEGame, ObjectInstanceDB> Databases = new();
            // Each database's texture paths by object name
            public readonly Dictionary<MEGame, Dictionary<string, List<string>>> TexturesByName = new();
            // Other TFCs found in the games, by name
            public Dictionary<string, string> OtherTfcs;
            public long BytesMoved, BytesWritten;
            public readonly List<string> Skipped = new();
        }

        /// <summary>The mod folder (DLC_MOD_X) of a package in its CookedPCConsole, or null</summary>
        private static string ModFolderOf(string packagePath)
        {
            var cooked = Path.GetDirectoryName(packagePath);
            var mod = cooked == null ? null : Path.GetDirectoryName(cooked);
            if (mod == null || !Path.GetFileName(cooked).StartsWith("CookedPC", StringComparison.OrdinalIgnoreCase)) return null;
            return Path.GetFileName(mod).StartsWith("DLC_", StringComparison.OrdinalIgnoreCase) ? mod : null;
        }

        private static Run OpenTfc(string cookedFolder, string modName)
        {
            var run = new Run { TfcName = $"Textures_{modName}" };
            string path = Path.Combine(cookedFolder, run.TfcName + ".tfc");
            if (File.Exists(path) && new FileInfo(path).Length >= 16)
            {
                run.Tfc = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
                run.TfcGuid = run.Tfc.ReadGuid();
                run.Tfc.Seek(0, SeekOrigin.End);
            }
            else
            {
                run.Tfc = File.Create(path);
                run.TfcGuid = Guid.NewGuid();
                run.Tfc.WriteGuid(run.TfcGuid);
            }
            run.StartLength = run.Tfc.Length;
            return run;
        }

        /// <summary>Puts the TFC back to how it was before the run (after a failure)</summary>
        private static void RollBack(Run run)
        {
            run.Tfc.Flush();
            run.Tfc.SetLength(run.StartLength);
        }

        /// <summary>Moves the open package's textures into its mod's TFC and saves the package, together: if either fails, the TFC is put back</summary>
        public static void ExternalizeCurrentFile(PackageEditorWindow pe)
        {
            var pcc = pe.Pcc;
            if (pcc == null || !pcc.Game.IsLEGame() || pcc.FilePath == null)
            {
                MessageBox.Show(pe, "Open an LE package from a mod's CookedPCConsole folder first.", "Move textures to mod TFC");
                return;
            }
            var mod = ModFolderOf(pcc.FilePath);
            if (mod == null)
            {
                MessageBox.Show(pe, "This package isn't in a mod's CookedPCConsole folder (DLC_...\\CookedPCConsole), so there's no mod TFC to move textures to.",
                    "Move textures to mod TFC");
                return;
            }
            string tfcPath = Path.Combine(Path.GetDirectoryName(pcc.FilePath), $"Textures_{Path.GetFileName(mod)}.tfc");
            if (MessageBox.Show(pe, $"Move this file's package-stored textures into\n{tfcPath}\nand save {Path.GetFileName(pcc.FilePath)}?\n\n" +
                                    "The TFC and the file are written together. Keep a backup of both.",
                    "Move textures to mod TFC", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            Run run;
            try
            {
                run = OpenTfc(Path.GetDirectoryName(pcc.FilePath), Path.GetFileName(mod));
            }
            catch (IOException e)
            {
                MessageBox.Show(pe, $"Couldn't open the mod's TFC: {e.Message}", "Move textures to mod TFC");
                return;
            }
            using (run.Tfc)
            {
                try
                {
                    if (Externalize(pcc, run) > 0) pcc.Save();
                }
                catch (Exception e)
                {
                    RollBack(run);
                    MessageBox.Show(pe, $"Stopped, and the TFC was put back as it was: {e.Message}\n\nThe file is changed in memory but not saved: reload it (Ctrl+Shift+R) without saving.",
                        "Move textures to mod TFC");
                    return;
                }
            }
            MessageBox.Show(pe, Summary(run, 1) + "\n\nThe file has been saved.", "Move textures to mod TFC");
        }

        /// <summary>Moves the textures of every package in the open package's mod into the mod's TFC, saving each changed package</summary>
        public static void ExternalizeModFolder(PackageEditorWindow pe)
        {
            var pcc = pe.Pcc;
            var mod = pcc?.FilePath == null ? null : ModFolderOf(pcc.FilePath);
            if (mod == null || !pcc.Game.IsLEGame())
            {
                MessageBox.Show(pe, "Open an LE package from the mod's CookedPCConsole folder first: every package in that folder is processed.", "Move textures to mod TFC");
                return;
            }
            var cooked = Path.GetDirectoryName(pcc.FilePath);
            var files = Directory.GetFiles(cooked, "*.pcc").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            if (MessageBox.Show(pe, $"Move the package-stored textures of all {files.Count} packages in\n{cooked}\ninto {Path.Combine(cooked, $"Textures_{Path.GetFileName(mod)}.tfc")}?\n\n" +
                                    "Each changed package is saved. Close other tool windows that have these files open, and keep a backup.",
                    "Move textures to mod TFC", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            pe.SetBusy("Moving textures to the mod's TFC");
            string summary = null;
            Task.Run(() =>
            {
                var run = OpenTfc(cooked, Path.GetFileName(mod));
                using (run.Tfc)
                {
                    int i = 0;
                    foreach (var file in files)
                    {
                        pe.BusyText = $"[{++i}/{files.Count}] {Path.GetFileName(file)}";
                        try
                        {
                            using var package = MEPackageHandler.OpenMEPackage(file, forceLoadFromDisk: true);
                            if (Externalize(package, run) > 0) package.Save();
                        }
                        catch (Exception e)
                        {
                            run.Skipped.Add($"{Path.GetFileName(file)}: failed, not saved: {e.Message}");
                        }
                    }
                }
                summary = Summary(run, files.Count);
            }).ContinueWithOnUIThread(t =>
            {
                pe.EndBusy();
                MessageBox.Show(pe, t.IsFaulted ? $"Stopped: {t.Exception?.InnerException?.Message}" : summary, "Move textures to mod TFC");
            });
        }

        private static string Summary(Run run, int packages)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{run.Textures} textures in {packages} package(s) now use {run.TfcName}.tfc: {run.Mips} mips, {run.BytesMoved / 1048576.0:0.0} MB out of the package(s).");
            sb.AppendLine($"{run.BytesWritten / 1048576.0:0.0} MB written to the TFC ({run.Reused} mips were already there and are shared).");
            if (run.Pulled > 0) sb.AppendLine($"{run.Pulled} of the textures were moved over from other TFCs.");
            if (run.Recovered > 0) sb.AppendLine($"{run.Recovered} of the textures used a TFC that's gone: their data came from the same texture in LE1/LE2/LE3.");
            if (run.Cleared > 0) sb.AppendLine($"{run.Cleared} textures with all their data in the package no longer name another mod's TFC.");
            if (run.Skipped.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Left as they are ({run.Skipped.Count}):");
                foreach (var s in run.Skipped.Take(25)) sb.AppendLine($"  {s}");
                if (run.Skipped.Count > 25) sb.AppendLine($"  ...and {run.Skipped.Count - 25} more");
            }
            return sb.ToString();
        }

        /// <summary>
        /// Reads <paramref name="tex"/>'s mips that are in <paramref name="tfcName"/>.tfc, found in the LE games (the package's first), into it, as
        /// package-stored mips with the same compression. Null if it did, or why not
        /// </summary>
        private static string PullFromOtherTfc(ExportEntry exp, UTexture2D tex, string tfcName, Run run)
        {
            if (string.IsNullOrEmpty(tfcName)) return "no TextureFileCacheName";
            if (run.OtherTfcs == null)
            {
                run.OtherTfcs = new(StringComparer.OrdinalIgnoreCase);
                var games = new[] { exp.Game, MEGame.LE2, MEGame.LE1, MEGame.LE3 }.Distinct();
                foreach (var game in games)
                {
                    if (MEDirectories.GetDefaultGamePath(game) is not { } root || !Directory.Exists(Path.Combine(root, "BioGame"))) continue;
                    // (enabled DLC first: a disabled folder starts with x)
                    foreach (var tfc in Directory.EnumerateFiles(Path.Combine(root, "BioGame"), "*.tfc", SearchOption.AllDirectories)
                                 .OrderBy(f => f.Contains($"{Path.DirectorySeparatorChar}x", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
                    {
                        var name = Path.GetFileNameWithoutExtension(tfc);
                        if (!name.Equals(run.TfcName, StringComparison.OrdinalIgnoreCase)) run.OtherTfcs.TryAdd(name, tfc);
                    }
                }
            }
            if (!run.OtherTfcs.TryGetValue(tfcName, out var path)) return $"{tfcName}.tfc isn't in LE1, LE2 or LE3";

            using var fs = File.OpenRead(path);
            // The texture's offsets are only good in the TFC it was made for
            var guid = new byte[16];
            fs.ReadExactly(guid);
            if (exp.GetProperty<StructProperty>("TFCFileGuid") is { } guidProp)
            {
                var expected = new byte[16];
                int i = 0;
                foreach (var part in new[] { "A", "B", "C", "D" })
                {
                    BitConverter.GetBytes(guidProp.GetProp<IntProperty>(part)?.Value ?? 0).CopyTo(expected, i);
                    i += 4;
                }
                if (!guid.AsSpan().SequenceEqual(expected)) return $"{path} is a different version of that TFC than the texture's (GUID mismatch)";
            }

            var read = new List<(UTexture2D.Texture2DMipMap Mip, byte[] Data)>();
            foreach (var mip in tex.Mips.Where(m => !m.IsEmpty && !m.IsLocallyStored))
            {
                int size = mip.IsCompressed ? mip.CompressedSize : mip.UncompressedSize;
                if (mip.DataOffset < 16 || (long)mip.DataOffset + size > fs.Length) return $"a mip is outside {path}";
                var data = new byte[size];
                fs.Seek(mip.DataOffset, SeekOrigin.Begin);
                fs.ReadExactly(data);
                read.Add((mip, data));
            }
            // (only once all are read: one that fails leaves the texture as it was)
            foreach (var (mip, data) in read)
            {
                mip.Mip = data;
                mip.StorageType = (StorageTypes)((int)mip.StorageType & ~(int)StorageFlags.externalFile);
            }
            return null;
        }

        /// <summary>
        /// For a texture whose TFC is gone: finds the same texture (its path, or else its name, with the same format and mip sizes) in LE2, LE1
        /// and LE3 with their object databases, and reads the data of the mips it has outside the package from it, uncompressed, into them as
        /// package-stored mips. Null if it did, or why not
        /// </summary>
        private static string RecoverFromGames(ExportEntry exp, UTexture2D tex, Run run)
        {
            var missing = tex.Mips.Where(m => !m.IsEmpty && !m.IsLocallyStored).ToList();
            string format = exp.GetProperty<EnumProperty>("Format")?.Value.Name;
            string name = exp.ObjectName.Instanced;
            var noDb = new List<MEGame>();
            foreach (var game in new[] { exp.Game, MEGame.LE2, MEGame.LE1, MEGame.LE3 }.Distinct())
            {
                if (!run.Databases.TryGetValue(game, out var db))
                {
                    db = null;
                    string dbPath = AppDirectories.GetObjectDatabasePath(game);
                    if (File.Exists(dbPath))
                    {
                        using var fs = File.OpenRead(dbPath);
                        db = ObjectInstanceDB.Deserialize(game, fs);
                    }
                    run.Databases[game] = db;
                }
                if (db == null)
                {
                    noDb.Add(game);
                    continue;
                }
                string root = MEDirectories.GetDefaultGamePath(game);
                if (root == null) continue;

                if (!run.TexturesByName.TryGetValue(game, out var byName))
                {
                    byName = new(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in db.GetAllObjectPaths(false))
                    {
                        if (db.HasClassNames && db.GetClassName(p) is not ("Texture2D" or "TextureFlipBook")) continue;
                        string objectName = p[(p.LastIndexOf('.') + 1)..];
                        if (!byName.TryGetValue(objectName, out var list)) byName[objectName] = list = [];
                        list.Add(p);
                    }
                    run.TexturesByName[game] = byName;
                }
                // Its path first, then textures of its name
                var paths = new List<string> { exp.InstancedFullPath };
                if (byName.TryGetValue(name, out var sameName)) paths.AddRange(sameName.Where(p => p != exp.InstancedFullPath));
                foreach (var ifp in paths)
                {
                    var files = db.GetFilesContainingObject(ifp);
                    if (files == null) continue;
                    foreach (var file in files.Select(f => Path.IsPathRooted(f) ? f : Path.Combine(root, f)).Where(File.Exists).Take(3))
                    {
                        using var package = MEPackageHandler.UnsafePartialLoad(file, x => x.InstancedFullPath == ifp);
                        if (package.FindExport(ifp) is not { } source || source.ClassName != exp.ClassName) continue;
                        var sourceTex = new Texture2D(source);
                        if (sourceTex.TextureFormat != format) continue;
                        var data = new List<byte[]>();
                        foreach (var mip in missing)
                        {
                            var sourceMip = sourceTex.Mips.FirstOrDefault(m => m.width == mip.SizeX && m.height == mip.SizeY && ((int)m.storageType & (int)StorageTypes.empty) == 0);
                            byte[] bytes = null;
                            try
                            {
                                if (sourceMip != null) bytes = Texture2D.GetTextureData(sourceMip, game);
                            }
                            catch (Exception)
                            {
                                bytes = null; // (its TFC is missing too)
                            }
                            if (bytes == null || bytes.Length != mip.UncompressedSize) break;
                            data.Add(bytes);
                        }
                        if (data.Count != missing.Count) continue;
                        for (int i = 0; i < missing.Count; i++)
                        {
                            missing[i].Mip = data[i];
                            missing[i].StorageType = StorageTypes.pccUnc;
                            missing[i].CompressedSize = data[i].Length;
                        }
                        return null;
                    }
                }
            }
            return noDb.Count == 0 ? "no texture with its name, format and sizes is in LE1, LE2 or LE3"
                : $"not found, and there's no object database for {string.Join(", ", noDb)} to search (Package Editor: Experiments > build the object DB)";
        }

        /// <summary>Moves <paramref name="pcc"/>'s textures' package-stored mips into the run's TFC; how many textures it changed</summary>
        private static int Externalize(IMEPackage pcc, Run run)
        {
            var target = LegendaryExplorerCore.Textures.TFCCompactor.GetTargetExternalStorageType(pcc.Game); // (extOodle in LE)
            var targetLocal = (StorageTypes)((int)target & ~(int)StorageFlags.externalFile); // (the same compression, in the package)
            int changed = 0;

            // Texture2D and flipbooks only: light and shadow maps, terrain weight maps and cube map faces are left in the package as the game has them
            foreach (var exp in pcc.Exports.Where(x => x.ClassName is "Texture2D" or "TextureFlipBook" && !x.ObjectName.Name.Contains("CubemapFace")).ToList())
            {
                var tex = ObjectBinary.From<UTexture2D>(exp);
                // A texture with all its data in the package can still name another mod's TFC (it was copied from it): it uses nothing there,
                // so the name and GUID go, unless it's moved into this mod's TFC below
                var staleTfc = exp.GetProperty<NameProperty>("TextureFileCacheName")?.Value.Name;
                if (!tex.Mips.Any(m => !m.IsEmpty && !m.IsLocallyStored) && !string.IsNullOrEmpty(staleTfc) &&
                    !string.Equals(staleTfc, run.TfcName, StringComparison.OrdinalIgnoreCase) &&
                    (tex.Mips.Count <= PackageStoredMips || !tex.Mips.Take(tex.Mips.Count - PackageStoredMips).Any(m => !m.IsEmpty && m.Mip is { Length: > 0 })))
                {
                    exp.RemoveProperty("TextureFileCacheName");
                    exp.RemoveProperty("TFCFileGuid");
                    run.Cleared++;
                    changed++;
                    continue;
                }
                if (tex.Mips.Count <= PackageStoredMips) continue;
                var moving = tex.Mips.Take(tex.Mips.Count - PackageStoredMips).Where(m => !m.IsEmpty && m.Mip is { Length: > 0 }).ToList();
                // A texture refers to one TFC. One whose mips are in another TFC has them read from it here, as if they were in the package
                var tfcName = exp.GetProperty<NameProperty>("TextureFileCacheName")?.Value.Name;
                if (tex.Mips.Any(m => !m.IsEmpty && !m.IsLocallyStored) && !string.Equals(tfcName, run.TfcName, StringComparison.OrdinalIgnoreCase))
                {
                    if (PullFromOtherTfc(exp, tex, tfcName, run) is { } problem)
                    {
                        // Its TFC is gone (or isn't the one it was made for): the same texture from the games it came from replaces its data
                        if (RecoverFromGames(exp, tex, run) is { } notFound)
                        {
                            run.Skipped.Add($"{exp.InstancedFullPath}: uses {tfcName}: {problem}; {notFound}");
                            continue;
                        }
                        run.Recovered++;
                    }
                    else run.Pulled++;
                    moving = tex.Mips.Take(tex.Mips.Count - PackageStoredMips).Where(m => !m.IsEmpty && m.Mip is { Length: > 0 }).ToList();
                }
                else if (moving.Count == 0) continue;
                if (!moving.All(m => m.IsLocallyStored))
                {
                    run.Skipped.Add($"{exp.InstancedFullPath}: mips stored partly outside the package");
                    continue;
                }

                foreach (var mip in moving)
                {
                    // Copies of a texture from the same port have the same stored bytes
                    string key = $"{(int)mip.StorageType}:{mip.UncompressedSize}:{Convert.ToHexString(SHA1.HashData(mip.Mip))}";
                    if (!run.Written.TryGetValue(key, out var placed))
                    {
                        byte[] data;
                        if (mip.StorageType == targetLocal)
                        {
                            data = mip.Mip; // (already compressed as the TFC's are)
                        }
                        else
                        {
                            byte[] raw = mip.Mip;
                            if (mip.StorageType != StorageTypes.pccUnc)
                            {
                                raw = new byte[mip.UncompressedSize];
                                using var ms = new MemoryStream(mip.Mip);
                                TextureCompression.DecompressTexture(raw, ms, mip.StorageType, mip.UncompressedSize, mip.CompressedSize);
                            }
                            data = TextureCompression.CompressTexture(raw, target);
                        }
                        if (run.Tfc.Position + data.Length > int.MaxValue)
                            throw new InvalidOperationException($"{run.TfcName}.tfc would pass 2 GB, which a texture's offsets can't address.");
                        placed = new TfcMip((int)run.Tfc.Position, data.Length, target);
                        run.Tfc.Write(data);
                        run.Written[key] = placed;
                        run.BytesWritten += data.Length;
                    }
                    else
                    {
                        run.Reused++;
                    }
                    run.BytesMoved += mip.Mip.Length;
                    mip.StorageType = placed.StorageType;
                    mip.DataOffset = placed.Offset;
                    mip.CompressedSize = placed.CompressedSize;
                    mip.Mip = Array.Empty<byte>();
                    run.Mips++;
                }

                exp.WriteProperty(new NameProperty(run.TfcName, "TextureFileCacheName"));
                exp.WriteProperty(new FGuid(run.TfcGuid).ToStructProperty("TFCFileGuid"));
                exp.RemoveProperty("NeverStream");
                exp.WriteBinary(tex);
                run.Textures++;
                changed++;
            }
            run.Tfc.Flush();
            return changed;
        }
    }
}
