using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.TLK.ME1;

namespace LegendaryExplorerCore.Dialogue.WikiImport
{
    /// <summary>
    /// Builds a <see cref="TlkLineTable"/> without a text file: the strings come from the BioTlkFile exports of LE1
    /// packages (e.g. a level's DSG_LOC_INT file), and each string's audio bank comes from the VO_&lt;id&gt; sound names
    /// inside the .icb files in the audio folder. Speakers aren't stored in either, so they are left blank.
    /// </summary>
    public static class TlkLineTableLoader
    {
        private static readonly Regex SoundNameRegex = new(@"VO_(\d+)");

        public static TlkLineTable FromPackages(IEnumerable<string> packagePaths, string audioFolder, StringBuilder log)
        {
            // String ID -> bank, from the sound names in each .icb
            var bankOf = new Dictionary<int, string>();
            foreach (string icbPath in Directory.EnumerateFiles(audioFolder, "*.icb"))
            {
                string bank = Path.GetFileNameWithoutExtension(icbPath);
                foreach (int id in SoundIdsInBank(File.ReadAllBytes(icbPath)))
                    bankOf.TryAdd(id, bank);
            }
            log?.AppendLine($"Audio banks: {bankOf.Values.Distinct().Count()} bank(s) naming {bankOf.Count} string ID(s).");

            // String ID -> text, male TLK first (the wiki uses the male wording)
            var texts = new Dictionary<int, string>();
            foreach (string path in packagePaths)
            {
                using IMEPackage pcc = MEPackageHandler.OpenMEPackage(path, forceLoadFromDisk: true);
                var tlkExports = pcc.Exports
                    .Where(e => e.ClassName == "BioTlkFile")
                    .OrderBy(e => e.ObjectName.Name.EndsWith("_M", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ToList();
                int before = texts.Count;
                foreach (ExportEntry export in tlkExports)
                {
                    var talkFile = new ME1TalkFile(export);
                    foreach (var stringRef in talkFile.StringRefs)
                    {
                        if (stringRef.StringID > 0 && !string.IsNullOrEmpty(stringRef.Data))
                            texts.TryAdd(stringRef.StringID, stringRef.Data);
                    }
                }
                log?.AppendLine($"{Path.GetFileName(path)}: {tlkExports.Count} TLK(s), {texts.Count - before} new string(s).");
            }

            var table = new TlkLineTable();
            int noBank = 0;
            foreach ((int id, string text) in texts.OrderBy(kv => kv.Key))
            {
                if (bankOf.TryGetValue(id, out string bank))
                    table.Add(new TlkLine { Bank = bank, StrRef = id, Speaker = "", Text = text });
                else
                    noBank++;
            }
            log?.AppendLine($"TLK table: {table.Count} string(s) with audio; {noBank} string(s) not in any bank were ignored.");
            return table;
        }

        /// <summary>String IDs named by VO_&lt;id&gt; / VO_&lt;id&gt;_M sounds in an ICB (names are UTF-16, at either byte alignment).</summary>
        public static HashSet<int> SoundIdsInBank(byte[] icb)
        {
            var ids = new HashSet<int>();
            foreach (int offset in new[] { 0, 1 })
            {
                int length = (icb.Length - offset) & ~1;
                if (length <= 0)
                    continue;
                string text = Encoding.Unicode.GetString(icb, offset, length);
                foreach (Match match in SoundNameRegex.Matches(text))
                {
                    if (int.TryParse(match.Groups[1].Value, out int id))
                        ids.Add(id);
                }
            }
            return ids;
        }
    }
}
