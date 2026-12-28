using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.TLK;
using LegendaryExplorerCore.TLK.ME1;

namespace LegendaryExplorer.UserControls.ExportLoaderControls
{
    /// <summary>
    /// ME1/LE1 have two copies of every TLK: a normal one and an _M one. This copies edits made in one to the other. No UI code in here.
    /// </summary>
    public static class TlkGenderSync
    {
        // tlk and tlk_M, tlk_DE and tlk_M_DE, GlobalTlk_tlk and GlobalTlk_tlk_M
        private static readonly Regex TlkName = new("^(?<name>.*tlk)(?<male>_M)?(?<language>_[A-Z]{2,4})?$", RegexOptions.IgnoreCase);

        /// <summary>
        /// Gets the _M version of a TLK, or the normal version of an _M one. Null if there isn't one.
        /// </summary>
        public static ExportEntry FindOther(ExportEntry tlk)
        {
            string name = tlk.ObjectName.Name;
            string otherName;
            if (TlkName.Match(name) is { Success: true } match)
            {
                otherName = $"{match.Groups["name"].Value}{(match.Groups["male"].Success ? "" : "_M")}{match.Groups["language"].Value}";
            }
            else
            {
                otherName = name.EndsWith("_M", System.StringComparison.OrdinalIgnoreCase) ? name[..^2] : $"{name}_M";
            }
            return tlk.FileRef.Exports.FirstOrDefault(exp => exp != tlk && exp.ClassName == tlk.ClassName && !exp.IsDefaultObject && exp.idxLink == tlk.idxLink
                                                             && exp.ObjectName.Number == tlk.ObjectName.Number
                                                             && exp.ObjectName.Name.Equals(otherName, System.StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The ID and text a string had when it was loaded
        /// </summary>
        public readonly record struct Original(int StringID, string Data);

        public static Dictionary<TLKStringRef, Original> TakeSnapshot(IEnumerable<TLKStringRef> strings)
        {
            var snapshot = new Dictionary<TLKStringRef, Original>(ReferenceEqualityComparer.Instance);
            foreach (TLKStringRef str in strings)
            {
                snapshot[str] = new Original(str.StringID, str.Data);
            }
            return snapshot;
        }

        /// <summary>
        /// Makes the same edits to the other TLK. Strings that weren't edited are left alone, as some are meant to be different in each.
        /// </summary>
        /// <returns>True if the other TLK was changed</returns>
        public static bool CopyEdits(Dictionary<TLKStringRef, Original> before, IReadOnlyCollection<TLKStringRef> after, ExportEntry other)
        {
            // Everything with an ID of 0 or less isn't an actual string, and is never shown in the editor
            var oldText = new Dictionary<int, string>();
            foreach (Original original in before.Values.Where(original => original.StringID > 0))
            {
                oldText[original.StringID] = original.Data;
            }
            HashSet<int> newIDs = after.Select(str => str.StringID).ToHashSet();

            List<TLKStringRef> otherStrings = new ME1TalkFile(other).StringRefs.ToList();
            var otherByID = new Dictionary<int, TLKStringRef>();
            foreach (TLKStringRef str in otherStrings)
            {
                otherByID[str.StringID] = str;
            }
            var result = new Dictionary<int, TLKStringRef>(otherByID);
            bool changed = false;

            foreach (int deletedID in oldText.Keys.Where(id => !newIDs.Contains(id)))
            {
                changed |= result.Remove(deletedID);
            }
            foreach (TLKStringRef str in after.Where(str => str.StringID > 0))
            {
                string text = str.Data;
                int flags = str.Flags;
                if (before.TryGetValue(str, out Original original) && original.Data == str.Data)
                {
                    if (original.StringID == str.StringID) continue;
                    // Only the ID was changed, so the other TLK keeps its own text
                    if (otherByID.TryGetValue(original.StringID, out TLKStringRef renamed))
                    {
                        text = renamed.Data;
                        flags = renamed.Flags;
                    }
                }
                else if (original.StringID == 0 && oldText.TryGetValue(str.StringID, out string old) && old == str.Data)
                {
                    // It was imported, but is the same as it was
                    continue;
                }
                if (result.TryGetValue(str.StringID, out TLKStringRef current) && current.Data == text && current.Flags == flags) continue;
                result[str.StringID] = new TLKStringRef(str.StringID, text, flags);
                changed = true;
            }

            if (!changed) return false;
            var huff = new HuffmanCompression();
            huff.LoadInputData(result.Values.ToList());
            huff.SerializeTalkfileToExport(other);
            return true;
        }
    }
}
