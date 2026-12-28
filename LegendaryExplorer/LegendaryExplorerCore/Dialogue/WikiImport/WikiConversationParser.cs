using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace LegendaryExplorerCore.Dialogue.WikiImport
{
    /// <summary>
    /// Reads the wiki markup of Mass Effect Wiki cut-content voiceline pages
    /// (e.g. "Mass Effect Cut Content/Global Plot 1 - Noveria Voicelines") into <see cref="ConversationSpec"/>s.
    /// Get the markup from the page's ?action=raw URL or its edit box.
    /// </summary>
    /// <remarks>
    /// Markup understood:
    /// <list type="bullet">
    /// <item><c>== name ==</c> headings, one conversation each</item>
    /// <item><c>'''Speaker''': text</c> lines, separated by &lt;br&gt; or new lines</item>
    /// <item><c>&lt;tabber&gt;</c> / <c>{{#tag:tabber|...}}</c> tab sets: squadmate or game-state variants</item>
    /// <item><c>&lt;div class="wheeltabber par-neu-ren"&gt;</c>: a dialogue wheel, one CSS code per tab in order</item>
    /// <item><c>''(Return to overarching choice)''</c>, <c>''(This option is only selectable ... Charm)''</c> and other italic notes</item>
    /// <item>collapsible "Data" boxes: <c>The above would trigger ''LE1.Plot.Path''.</c></item>
    /// </list>
    /// </remarks>
    public static class WikiConversationParser
    {
        private static readonly Regex HeadingRegex = new(@"^(={2,6})\s*(.+?)\s*\1\s*$", RegexOptions.Multiline);
        private static readonly Regex PartRegex = new(@"\s*\((\d+)\)\s*$");
        private static readonly Regex BankRegex = new(@"([A-Za-z0-9_]+\.isb)", RegexOptions.IgnoreCase);
        private static readonly Regex ContextRegex = new(@"\{\{note\|Context:\}\}(.*)", RegexOptions.IgnoreCase);
        private static readonly Regex SpeakersHeaderRegex = new(@"'''Speakers?'''\s*:", RegexOptions.IgnoreCase);
        private static readonly Regex GenderRegex = new(@"\[([^\[\]/]+)/([^\[\]/]+)\]");
        private static readonly Regex PlotDataRegex = new(@"would\s+(trigger|require)\s+(.+)", RegexOptions.IgnoreCase);

        /// <summary>
        /// Parses every conversation section on a page.
        /// </summary>
        public static List<ConversationSpec> ParsePage(string wikitext)
        {
            var result = new List<ConversationSpec>();
            if (string.IsNullOrWhiteSpace(wikitext))
                return result;

            wikitext = wikitext.Replace("\r\n", "\n");
            var headings = HeadingRegex.Matches(wikitext);
            for (int h = 0; h < headings.Count; h++)
            {
                Match heading = headings[h];
                int start = heading.Index + heading.Length;
                int end = h + 1 < headings.Count ? headings[h + 1].Index : wikitext.Length;
                result.Add(ParseSection(heading.Groups[2].Value, wikitext[start..end]));
            }
            return result;
        }

        /// <summary>
        /// Parses one section: its heading text (without the = signs) and everything under it.
        /// </summary>
        public static ConversationSpec ParseSection(string heading, string sectionText)
        {
            sectionText = sectionText.Replace("\r\n", "\n");
            var spec = new ConversationSpec { Heading = heading.Trim() };

            string names = spec.Heading;
            Match part = PartRegex.Match(names);
            if (part.Success)
            {
                spec.Part = int.Parse(part.Groups[1].Value);
                names = names[..part.Index];
            }
            spec.ConversationNames.AddRange(names.Split('/').Select(n => n.Trim()).Where(n => n.Length > 0));

            // Header (notes, context, speakers) is everything above the ---- rule
            string header, body;
            int rule = IndexOfLine(sectionText, "----");
            if (rule >= 0)
            {
                header = sectionText[..rule];
                body = sectionText[(sectionText.IndexOf('\n', rule) is var nl && nl >= 0 ? nl + 1 : sectionText.Length)..];
            }
            else
            {
                // No rule: the body starts after the last speaker bullet
                int lastBullet = sectionText.LastIndexOf("\n*", StringComparison.Ordinal);
                int bodyStart = lastBullet >= 0 ? sectionText.IndexOf('\n', lastBullet + 1) : 0;
                if (bodyStart < 0) bodyStart = sectionText.Length;
                header = sectionText[..bodyStart];
                body = sectionText[bodyStart..];
                spec.Warnings.Add("No ---- rule under the speaker list; guessed where the conversation starts.");
            }

            ParseHeader(header, spec);

            var parser = new BodyParser(spec.Warnings);
            spec.Body.AddRange(parser.ParseBlock(body));
            return spec;
        }

        private static void ParseHeader(string header, ConversationSpec spec)
        {
            foreach (string line in header.Split('\n'))
            {
                if (line.StartsWith("{{Note}}", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (Match bank in BankRegex.Matches(line))
                    {
                        if (!spec.AudioBanks.Contains(bank.Groups[1].Value, StringComparer.OrdinalIgnoreCase))
                            spec.AudioBanks.Add(bank.Groups[1].Value);
                    }
                }
                else if (ContextRegex.Match(line) is { Success: true } context)
                {
                    spec.Context = Clean(context.Groups[1].Value);
                }
            }

            Match speakersHeader = SpeakersHeaderRegex.Match(header);
            if (!speakersHeader.Success)
                return;

            foreach (string line in header[(speakersHeader.Index + speakersHeader.Length)..].Split('\n'))
            {
                string trimmed = line.Trim();
                if (!trimmed.StartsWith('*'))
                    continue;

                trimmed = trimmed.TrimStart('*').Trim();
                string notes = "";
                int noteStart = trimmed.IndexOf("''(", StringComparison.Ordinal);
                if (noteStart >= 0)
                {
                    notes = trimmed[noteStart..].ToLowerInvariant();
                    trimmed = trimmed[..noteStart];
                }

                spec.Speakers.Add(new SpeakerSpec
                {
                    Name = Clean(trimmed),
                    SquadDependent = notes.Contains("squad-dependent"),
                    ChoiceDependent = notes.Contains("choice-dependent"),
                    Missing = notes.Contains("missing")
                });
            }
        }

        private static int IndexOfLine(string text, string line)
        {
            int index = 0;
            while (index < text.Length)
            {
                int end = text.IndexOf('\n', index);
                if (end < 0) end = text.Length;
                if (text[index..end].Trim() == line)
                    return index;
                index = end + 1;
            }
            return -1;
        }

        /// <summary>
        /// Removes wiki markup: links, bold/italic quotes, templates, HTML tags and entities.
        /// </summary>
        public static string Clean(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";

            text = text.Replace("{{!}}", "|");
            text = Regex.Replace(text, @"\[\[([^\]|]*)\|([^\]]*)\]\]", "$2");
            text = Regex.Replace(text, @"\[\[([^\]]*)\]\]", "$1");
            text = Regex.Replace(text, @"\{\{(?:Paragon|Renegade)\|([^}]*)\}\}", "$1", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\{\{[^{}]*\}\}", "");
            text = text.Replace("'''", "").Replace("''", "");
            text = Regex.Replace(text, "<[^>]+>", "");
            text = WebUtility.HtmlDecode(text);
            text = Regex.Replace(text, @"\s+", " ");
            return text.Trim();
        }

        /// <summary>
        /// Resolves "[his/her]"-style pieces for each gender.
        /// </summary>
        public static (string male, string female) SplitGender(string text)
        {
            if (!GenderRegex.IsMatch(text))
                return (text, text);
            return (GenderRegex.Replace(text, "$1"), GenderRegex.Replace(text, "$2"));
        }

        /// <summary>LE1 squadmates, for tab sets whose first tab forgets the "Squadmate:" prefix.</summary>
        private static readonly HashSet<string> SquadmateNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Kaidan", "Ashley", "Garrus", "Wrex", "Liara", "Tali"
        };

        private static WheelSlot SlotFromCode(string code) => code switch
        {
            "cha" => WheelSlot.Charm,
            "inv" => WheelSlot.Investigate,
            "int" => WheelSlot.Intimidate,
            "par" => WheelSlot.Paragon,
            "neu" => WheelSlot.Neutral,
            "ren" => WheelSlot.Renegade,
            _ => WheelSlot.Unknown
        };

        /// <summary>
        /// Recursive parser for a conversation body. Works on substrings, so nested tab sets are just nested calls.
        /// </summary>
        private class BodyParser
        {
            private const string HtmlTabSeparator = "|-|";
            private const string TagTabSeparator = "{{!}}-{{!}}";
            private const string TagTabberOpen = "{{#tag:tabber|";

            private readonly List<string> Warnings;

            public BodyParser(List<string> warnings)
            {
                Warnings = warnings;
            }

            public List<SpecItem> ParseBlock(string text)
            {
                var items = new List<SpecItem>();
                int i = 0;
                while (i < text.Length)
                {
                    if (char.IsWhiteSpace(text[i]))
                    {
                        i++;
                    }
                    else if (At(text, i, "<br"))
                    {
                        int close = text.IndexOf('>', i);
                        i = close < 0 ? text.Length : close + 1;
                    }
                    else if (At(text, i, "----"))
                    {
                        i = LineEnd(text, i);
                    }
                    else if (At(text, i, "<div"))
                    {
                        int tagEnd = text.IndexOf('>', i);
                        int close = FindClose(text, i, "<div", "</div>");
                        if (tagEnd < 0 || close < 0)
                        {
                            Warnings.Add($"Unclosed <div> near: {Snippet(text, i)}");
                            break;
                        }
                        string tag = text[i..(tagEnd + 1)];
                        string inner = text[(tagEnd + 1)..close];
                        i = close + "</div>".Length;

                        string cls = Regex.Match(tag, "class=\"([^\"]*)\"").Groups[1].Value;
                        if (cls.Contains("wheeltabber"))
                        {
                            if (ParseWheel(cls, inner) is ChoiceSpec choice)
                                items.Add(choice);
                        }
                        else if (cls.Contains("mw-collapsible"))
                        {
                            items.AddRange(ParsePlotData(inner));
                        }
                        else
                        {
                            items.AddRange(ParseBlock(inner));
                        }
                    }
                    else if (At(text, i, "<tabber>"))
                    {
                        int close = FindClose(text, i, "<tabber>", "</tabber>");
                        if (close < 0)
                        {
                            Warnings.Add($"Unclosed <tabber> near: {Snippet(text, i)}");
                            break;
                        }
                        string inner = text[(i + "<tabber>".Length)..close];
                        i = close + "</tabber>".Length;
                        items.Add(ParseVariantGroup(SplitTabs(inner, HtmlTabSeparator)));
                    }
                    else if (At(text, i, TagTabberOpen))
                    {
                        int close = FindClose(text, i, "{{", "}}");
                        if (close < 0)
                        {
                            Warnings.Add($"Unclosed {{{{#tag:tabber near: {Snippet(text, i)}");
                            break;
                        }
                        string inner = text[(i + TagTabberOpen.Length)..close];
                        i = close + 2;
                        items.Add(ParseVariantGroup(SplitTabs(inner, TagTabSeparator)));
                    }
                    else if (At(text, i, "{{"))
                    {
                        // Some other template; nothing in it is dialogue
                        int close = FindClose(text, i, "{{", "}}");
                        i = close < 0 ? LineEnd(text, i) : close + 2;
                    }
                    else if (At(text, i, "'''"))
                    {
                        i = ParseLine(text, i, items);
                    }
                    else if (At(text, i, "''("))
                    {
                        int close = text.IndexOf(")''", i, StringComparison.Ordinal);
                        if (close < 0)
                        {
                            Warnings.Add($"Unclosed italic note near: {Snippet(text, i)}");
                            i = LineEnd(text, i);
                            continue;
                        }
                        items.Add(ParseNote(text[(i + 3)..close]));
                        i = close + 3;
                    }
                    else
                    {
                        int end = NextStructureStart(text, i);
                        string stray = Clean(text[i..end]);
                        if (stray.Length > 0)
                            Warnings.Add($"Unrecognized text: {stray}");
                        i = Math.Max(end, i + 1);
                    }
                }
                return items;
            }

            private int ParseLine(string text, int i, List<SpecItem> items)
            {
                int nameEnd = text.IndexOf("'''", i + 3, StringComparison.Ordinal);
                if (nameEnd < 0)
                {
                    Warnings.Add($"Unclosed speaker name near: {Snippet(text, i)}");
                    return LineEnd(text, i);
                }

                string speaker = Clean(text[(i + 3)..nameEnd]);
                int j = nameEnd + 3;
                if (j < text.Length && text[j] == ':')
                    j++;

                int end = NextStructureStart(text, j);
                string raw = text[j..end].Trim();
                string clean = Clean(raw);
                bool missing = clean == "(Missing)";
                (string male, string female) = SplitGender(clean);

                items.Add(new LineSpec
                {
                    Speaker = speaker,
                    Text = missing ? "" : clean,
                    TextMale = missing ? "" : male,
                    TextFemale = missing ? "" : female,
                    IsMissing = missing
                });
                return end;
            }

            /// <summary>Where the text of a line stops: a line break, a new line, or the start of a nested structure.</summary>
            private static int NextStructureStart(string text, int from)
            {
                int end = text.Length;
                foreach (string stop in new[] { "<br", "\n", "<div", "<tabber>", TagTabberOpen })
                {
                    int index = text.IndexOf(stop, from, StringComparison.Ordinal);
                    if (index >= 0 && index < end)
                        end = index;
                }
                return end;
            }

            private static SpecItem ParseNote(string content)
            {
                string clean = Clean(content);
                if (clean.StartsWith("Return to overarching", StringComparison.OrdinalIgnoreCase))
                    return new ReturnSpec { Target = ReturnTarget.OverarchingChoice };
                if (clean.StartsWith("Return to last", StringComparison.OrdinalIgnoreCase))
                    return new ReturnSpec { Target = ReturnTarget.LastChoice };
                if (clean.Contains("only selectable", StringComparison.OrdinalIgnoreCase))
                {
                    if (clean.Contains("Charm", StringComparison.OrdinalIgnoreCase))
                        return new RequirementSpec { Skill = SkillRequirement.Charm };
                    if (clean.Contains("Intimidate", StringComparison.OrdinalIgnoreCase))
                        return new RequirementSpec { Skill = SkillRequirement.Intimidate };
                }
                return new NoteSpec { Text = clean };
            }

            private IEnumerable<SpecItem> ParsePlotData(string inner)
            {
                foreach (string line in inner.Split('\n'))
                {
                    Match match = PlotDataRegex.Match(line);
                    if (!match.Success)
                        continue;

                    string verb = match.Groups[1].Value.ToLowerInvariant();
                    foreach (string piece in Regex.Split(match.Groups[2].Value, @"\s+and\s+"))
                    {
                        string path = Clean(piece).TrimEnd('.', ' ');
                        if (path.Length > 0)
                            yield return new PlotDataSpec { Verb = verb, PlotPath = path };
                    }
                }
            }

            private ChoiceSpec ParseWheel(string cls, string inner)
            {
                string[] tokens = cls.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string slotToken = tokens.SkipWhile(t => t != "wheeltabber").Skip(1).FirstOrDefault(t => !t.StartsWith("col-")) ?? "";
                List<WheelSlot> slots = slotToken.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(SlotFromCode).ToList();
                HashSet<WheelSlot> colored = tokens.Where(t => t.StartsWith("col-")).Select(t => SlotFromCode(t[4..])).ToHashSet();

                List<(string label, string content)> tabs;
                string trimmed = inner.Trim();
                if (trimmed.StartsWith("<tabber>"))
                {
                    int close = FindClose(trimmed, 0, "<tabber>", "</tabber>");
                    tabs = SplitTabs(trimmed["<tabber>".Length..(close < 0 ? trimmed.Length : close)], HtmlTabSeparator);
                }
                else if (trimmed.StartsWith(TagTabberOpen))
                {
                    int close = FindClose(trimmed, 0, "{{", "}}");
                    tabs = SplitTabs(trimmed[TagTabberOpen.Length..(close < 0 ? trimmed.Length : close)], TagTabSeparator);
                }
                else
                {
                    Warnings.Add($"Wheel '{cls}' has no tab set inside it.");
                    return null;
                }

                if (tabs.Count != slots.Count)
                {
                    Warnings.Add($"Wheel '{slotToken}' has {slots.Count} slot codes but {tabs.Count} options ({string.Join(", ", tabs.Select(t => Clean(t.label)))}).");
                }

                var choice = new ChoiceSpec { WheelClass = cls };
                for (int k = 0; k < tabs.Count; k++)
                {
                    WheelSlot slot = k < slots.Count ? slots[k] : WheelSlot.Unknown;
                    var option = new ChoiceOptionSpec
                    {
                        Paraphrase = Clean(tabs[k].label),
                        Slot = slot,
                        IsColored = colored.Contains(slot)
                    };
                    option.Body.AddRange(ParseBlock(tabs[k].content));
                    choice.Options.Add(option);
                }
                return choice;
            }

            private VariantGroupSpec ParseVariantGroup(List<(string label, string content)> tabs)
            {
                var group = new VariantGroupSpec { Kind = VariantKind.State, Subject = "Variant" };
                for (int k = 0; k < tabs.Count; k++)
                {
                    string label = Clean(tabs[k].label);
                    if (k == 0)
                    {
                        int colon = label.IndexOf(':');
                        if (colon > 0)
                        {
                            group.Subject = label[..colon].Trim();
                            label = label[(colon + 1)..].Trim();
                        }
                        else if (tabs.All(t => SquadmateNames.Contains(Clean(t.label))))
                        {
                            // e.g. "Wrex", "Liara", "Tali": a squadmate set without the "Squadmate:" prefix
                            group.Subject = "Squadmate";
                        }
                        else
                        {
                            Warnings.Add($"Tab set starting with '{label}' doesn't say what it depends on.");
                        }
                        group.Kind = group.Subject.Equals("Squadmate", StringComparison.OrdinalIgnoreCase)
                            ? VariantKind.Squadmate
                            : VariantKind.State;
                    }

                    var variant = new VariantSpec { Label = label };
                    variant.Body.AddRange(ParseBlock(tabs[k].content));
                    group.Variants.Add(variant);
                }
                return group;
            }

            /// <summary>
            /// Splits the inside of a tab set into (label, content) pairs at top-level separators only,
            /// so separators belonging to nested tab sets are left alone.
            /// </summary>
            private static List<(string label, string content)> SplitTabs(string inner, string separator)
            {
                var raws = new List<string>();
                int depthBraces = 0, depthTabber = 0, depthDiv = 0;
                int tabStart = -1;
                int i = 0;
                while (i < inner.Length)
                {
                    bool topLevel = depthBraces == 0 && depthTabber == 0 && depthDiv == 0;
                    if (topLevel && At(inner, i, separator))
                    {
                        if (tabStart >= 0)
                            raws.Add(inner[tabStart..i]);
                        i += separator.Length;
                        tabStart = i;
                    }
                    else if (At(inner, i, "{{!}}"))
                    {
                        i += 5;
                    }
                    else if (At(inner, i, "{{"))
                    {
                        depthBraces++;
                        i += 2;
                    }
                    else if (At(inner, i, "}}"))
                    {
                        depthBraces = Math.Max(0, depthBraces - 1);
                        i += 2;
                    }
                    else if (At(inner, i, "<tabber>"))
                    {
                        depthTabber++;
                        i += 8;
                    }
                    else if (At(inner, i, "</tabber>"))
                    {
                        depthTabber = Math.Max(0, depthTabber - 1);
                        i += 9;
                    }
                    else if (At(inner, i, "<div"))
                    {
                        depthDiv++;
                        i += 4;
                    }
                    else if (At(inner, i, "</div>"))
                    {
                        depthDiv = Math.Max(0, depthDiv - 1);
                        i += 6;
                    }
                    else
                    {
                        i++;
                    }
                }
                if (tabStart >= 0)
                    raws.Add(inner[tabStart..]);

                var tabs = new List<(string, string)>();
                foreach (string raw in raws)
                {
                    int eq = raw.IndexOf('=');
                    tabs.Add(eq < 0 ? (raw.Trim(), "") : (raw[..eq].Trim(), raw[(eq + 1)..]));
                }
                return tabs;
            }

            /// <summary>
            /// Index of the close token that matches the open token at <paramref name="start"/>, or -1.
            /// For braces, "{{!}}" counts as neither.
            /// </summary>
            private static int FindClose(string text, int start, string open, string close)
            {
                int depth = 0;
                int i = start;
                while (i < text.Length)
                {
                    if (open == "{{" && At(text, i, "{{!}}"))
                    {
                        i += 5;
                    }
                    else if (At(text, i, open))
                    {
                        depth++;
                        i += open.Length;
                    }
                    else if (At(text, i, close))
                    {
                        depth--;
                        if (depth == 0)
                            return i;
                        i += close.Length;
                    }
                    else
                    {
                        i++;
                    }
                }
                return -1;
            }

            private static bool At(string text, int index, string token) =>
                string.CompareOrdinal(text, index, token, 0, token.Length) == 0;

            private static int LineEnd(string text, int from)
            {
                int nl = text.IndexOf('\n', from);
                return nl < 0 ? text.Length : nl + 1;
            }

            private static string Snippet(string text, int index) =>
                text.Substring(index, Math.Min(60, text.Length - index)).Replace("\n", " ");
        }
    }
}
