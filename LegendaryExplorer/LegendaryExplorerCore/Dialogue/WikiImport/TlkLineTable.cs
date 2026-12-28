using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using LegendaryExplorerCore.Helpers;

namespace LegendaryExplorerCore.Dialogue.WikiImport
{
    /// <summary>One TLK string that belongs to an audio bank: bank, string ID, speaker and text.</summary>
    public class TlkLine
    {
        public string Bank { get; set; }
        public int StrRef { get; set; }
        public string Speaker { get; set; }
        public string Text { get; set; }
        internal string Normalized { get; set; }

        public override string ToString() => $"{StrRef} {Speaker}: {Text}";
    }

    /// <summary>
    /// A table of the TLK strings for a set of audio banks, read from a tab-separated file: either with a header row
    /// naming the columns (Conversation/Bank, TLK Ref, Speaker, Line), or <c>bank &lt;tab&gt; strref &lt;tab&gt; speaker &lt;tab&gt; text</c>.
    /// Matches wiki lines to these strings, splitting a wiki line into several strings where the wiki merged them.
    /// </summary>
    public class TlkLineTable
    {
        private readonly Dictionary<string, List<TlkLine>> ByBank = new(StringComparer.OrdinalIgnoreCase);

        public int Count => ByBank.Values.Sum(l => l.Count);

        public IEnumerable<TlkLine> LinesInBank(string bank) =>
            ByBank.TryGetValue(bank, out var lines) ? lines : Enumerable.Empty<TlkLine>();

        public TlkLine Find(string bank, int strRef) => LinesInBank(bank).FirstOrDefault(l => l.StrRef == strRef);

        public static TlkLineTable Load(string path) => Parse(File.ReadAllText(path));

        private static readonly Lazy<TlkLineTable> BuiltInLE1 = new(() =>
            Parse(LegendaryExplorerCoreUtilities.LoadStringFromCompressedResource("WikiImport.zip", "ME1_Lines.tsv")));

        /// <summary>
        /// Every LE1 line (Conversation, TLK Ref, Speaker, Line) from the "ME Lines" sheet that ships with LEC.
        /// Loaded once; treat it as read-only.
        /// </summary>
        public static TlkLineTable LoadBuiltInLE1() => BuiltInLE1.Value;

        /// <summary>
        /// Reads a tab-separated table. With a header row, the columns are found by name, in any order
        /// (e.g. the "ME Lines" sheet: File, Conversation, TLK Ref, Speaker, Line, Usage); extra columns are ignored.
        /// Without one, the columns are bank, string ID, speaker, text.
        /// </summary>
        public static TlkLineTable Parse(string text)
        {
            var table = new TlkLineTable();
            int bankCol = 0, strRefCol = 1, speakerCol = 2, textCol = 3;
            bool textIsLast = true;
            var seen = new HashSet<(string, int)>();
            bool first = true;

            foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                if (raw.Trim().Length == 0)
                    continue;
                string[] parts = raw.Split('\t');

                if (first)
                {
                    first = false;
                    if (TryReadHeader(parts, out int b, out int r, out int sp, out int t))
                    {
                        (bankCol, strRefCol, speakerCol, textCol) = (b, r, sp, t);
                        textIsLast = false;
                        continue;
                    }
                }

                if (parts.Length <= Math.Max(Math.Max(bankCol, strRefCol), textCol)
                    || !int.TryParse(parts[strRefCol].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int strRef))
                    continue;

                string bank = parts[bankCol].Trim();
                // The same string can be listed once per file it is used in; keep one per bank
                if (bank.Length == 0 || !seen.Add((bank.ToLowerInvariant(), strRef)))
                    continue;

                table.Add(new TlkLine
                {
                    Bank = bank,
                    StrRef = strRef,
                    Speaker = speakerCol >= 0 && speakerCol < parts.Length ? parts[speakerCol].Trim() : "",
                    Text = (textIsLast ? string.Join("\t", parts.Skip(textCol)) : parts[textCol]).Trim()
                });
            }
            return table;
        }

        /// <summary>Finds the columns by their header names. False if this row isn't a header.</summary>
        private static bool TryReadHeader(string[] cells, out int bank, out int strRef, out int speaker, out int text)
        {
            int Find(params string[] names)
            {
                for (int i = 0; i < cells.Length; i++)
                {
                    string c = Regex.Replace(cells[i].Trim().ToLowerInvariant(), @"[^a-z]", "");
                    if (names.Contains(c))
                        return i;
                }
                return -1;
            }

            bank = Find("bank", "conversation", "conv", "audiobank");
            strRef = Find("tlkref", "strref", "stringid", "stringref", "tlkid", "id");
            speaker = Find("speaker", "character");
            text = Find("line", "text", "string");
            return bank >= 0 && strRef >= 0 && text >= 0;
        }

        public void Add(TlkLine line)
        {
            line.Normalized = Normalize(line.Text);
            if (!ByBank.TryGetValue(line.Bank, out var list))
            {
                list = new List<TlkLine>();
                ByBank[line.Bank] = list;
            }
            list.Add(line);
        }

        /// <summary>
        /// Finds the TLK strings that make up a wiki line, in order. A wiki line is often several TLK strings joined
        /// together; small wording differences between the wiki and the TLK are tolerated.
        /// </summary>
        /// <returns>The matching strings, or null if some part of the line could not be matched.</returns>
        public List<TlkLine> Match(string bank, string speaker, string text) => Match(bank, speaker, text, null, out _);

        /// <param name="avoid">String IDs already used nearby (e.g. by another squadmate in the same set). When two strings
        /// match equally well, one not in this set is preferred, so identical lines get different IDs.</param>
        /// <param name="ambiguous">True if the choice between equally good strings had to be guessed.</param>
        public List<TlkLine> Match(string bank, string speaker, string text, ISet<int> avoid, out bool ambiguous)
        {
            ambiguous = false;
            string rest = Normalize(text);
            var candidates = LinesInBank(bank)
                .Where(l => SpeakerMatches(speaker, l.Speaker) && l.Normalized.Length > 0)
                .OrderBy(l => l.StrRef)
                .ToList();
            var result = new List<TlkLine>();

            while (rest.Length > 0)
            {
                TlkLine best = null;
                double bestScore = 0;
                int bestCut = 0;
                foreach (TlkLine candidate in candidates)
                {
                    string n = candidate.Normalized;
                    for (int k = -6; k <= 6; k++)
                    {
                        int cut = n.Length + k;
                        if (cut <= 0 || cut > rest.Length)
                            continue;
                        if (cut < rest.Length && rest[cut] != ' ')
                            continue; // only cut between words
                        double score = Similarity(rest[..cut], n);
                        if (score < 0.85)
                            continue;
                        // Prefer the closer match; on a tie, the longer string (fewer pieces), then one not used nearby
                        bool better = best == null || score > bestScore + 1e-9;
                        if (!better && Math.Abs(score - bestScore) < 1e-9)
                        {
                            if (n.Length != best.Normalized.Length)
                                better = n.Length > best.Normalized.Length;
                            else if (candidate.StrRef != best.StrRef && n == best.Normalized)
                            {
                                bool candidateFree = avoid == null || !avoid.Contains(candidate.StrRef);
                                bool bestFree = avoid == null || !avoid.Contains(best.StrRef);
                                better = candidateFree && !bestFree;
                            }
                        }
                        if (better)
                        {
                            best = candidate;
                            bestScore = score;
                            bestCut = cut;
                        }
                    }
                }

                if (best == null)
                    return null;

                // Several different strings with exactly this text and no speaker to tell them apart
                if (string.IsNullOrEmpty(best.Speaker) && candidates.Count(c => c.Normalized == best.Normalized) > 1)
                    ambiguous = true;
                result.Add(best);
                rest = rest[bestCut..].Trim();
            }
            return result;
        }

        /// <summary>The wiki uses short names ("Grunt", "Tali", "Kaidan"); the table may use full ones ("Vasilis grunt", "Tali'Zorah", "Kaidan Alenko").</summary>
        public static bool SpeakerMatches(string wikiSpeaker, string tableSpeaker)
        {
            if (string.IsNullOrWhiteSpace(tableSpeaker))
                return true; // strings read from a package carry no speaker
            if (string.IsNullOrWhiteSpace(wikiSpeaker))
                return false;
            return tableSpeaker.Contains(wikiSpeaker, StringComparison.OrdinalIgnoreCase)
                || wikiSpeaker.Contains(tableSpeaker, StringComparison.OrdinalIgnoreCase);
        }

        internal static string Normalize(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "";
            s = s.ToLowerInvariant().Replace('’', '\'').Replace("…", "...");
            s = Regex.Replace(s, @"\[[^\]/]*\]", " "); // stage directions like [cough]
            s = Regex.Replace(s, @"\[([^\[\]/]+)/[^\[\]/]+\]", "$1"); // [his/her] -> his
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
            return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        }

        /// <summary>1 - (edit distance / longer length).</summary>
        internal static double Similarity(string a, string b)
        {
            if (a.Length == 0 && b.Length == 0)
                return 1;
            int[] prev = new int[b.Length + 1];
            int[] cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++)
                prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                (prev, cur) = (cur, prev);
            }
            return 1.0 - (double)prev[b.Length] / Math.Max(a.Length, b.Length);
        }
    }
}
