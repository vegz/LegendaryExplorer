using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LegendaryExplorerCore.Dialogue.WikiImport
{
    /// <summary>
    /// A conversation as described by one section of a Mass Effect Wiki cut-content page.
    /// This is a faithful tree of what the page says; turning it into BioConversation nodes is the builder's job.
    /// </summary>
    public class ConversationSpec
    {
        /// <summary>Section heading as written, e.g. "gbl01_gregor (2)".</summary>
        public string Heading { get; set; }

        /// <summary>Conversation names from the heading, e.g. ["gbl01_gregor"]. Some sections cover several ("gbl01_gregor / gbl01_jered").</summary>
        public List<string> ConversationNames { get; } = new();

        /// <summary>Part number from a heading like "gbl01_gregor (2)", or null.</summary>
        public int? Part { get; set; }

        /// <summary>ISACT audio banks named in the section's note, e.g. "gbl01_gregor.isb".</summary>
        public List<string> AudioBanks { get; } = new();

        /// <summary>The section's "Context:" text, cleaned of wiki markup.</summary>
        public string Context { get; set; }

        public List<SpeakerSpec> Speakers { get; } = new();

        /// <summary>The conversation itself, in page order.</summary>
        public List<SpecItem> Body { get; } = new();

        /// <summary>Anything the parser could not understand. Empty when the whole section parsed.</summary>
        public List<string> Warnings { get; } = new();

        /// <summary>Every line in the conversation, depth first.</summary>
        public IEnumerable<LineSpec> AllLines() => SpecItem.Flatten(Body).OfType<LineSpec>();

        /// <summary>
        /// A readable, indented outline of the whole conversation, for previewing an import.
        /// </summary>
        public string ToOutline()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{Heading}   (conversation: {string.Join(", ", ConversationNames)}{(Part is { } p ? $", part {p}" : "")})");
            if (AudioBanks.Count > 0)
                sb.AppendLine($"Audio banks: {string.Join(", ", AudioBanks)}");
            if (!string.IsNullOrEmpty(Context))
                sb.AppendLine($"Context: {Context}");
            foreach (var speaker in Speakers)
            {
                var flags = new List<string>();
                if (speaker.SquadDependent) flags.Add("squad-dependent");
                if (speaker.ChoiceDependent) flags.Add("choice-dependent");
                if (speaker.Missing) flags.Add("missing");
                sb.AppendLine($"Speaker: {speaker.Name}{(flags.Count > 0 ? $" ({string.Join(", ", flags)})" : "")}");
            }
            sb.AppendLine();
            AppendOutline(sb, Body, 0);
            foreach (string warning in Warnings)
                sb.AppendLine($"WARNING: {warning}");
            return sb.ToString();
        }

        private static void AppendOutline(StringBuilder sb, List<SpecItem> items, int depth)
        {
            string pad = new(' ', depth * 4);
            foreach (var item in items)
            {
                switch (item)
                {
                    case ChoiceSpec choice:
                        sb.AppendLine($"{pad}WHEEL");
                        foreach (var option in choice.Options)
                        {
                            string requirement = option.Requirement is { } r ? $", needs {r}" : "";
                            sb.AppendLine($"{pad}  > [{option.Slot}{requirement}] \"{option.Paraphrase}\"");
                            AppendOutline(sb, option.Body.Where(b => b is not RequirementSpec).ToList(), depth + 1);
                        }
                        break;
                    case VariantGroupSpec group:
                        sb.AppendLine($"{pad}DEPENDS ON {group.Subject}");
                        foreach (var variant in group.Variants)
                        {
                            sb.AppendLine($"{pad}  ? {variant.Label}");
                            AppendOutline(sb, variant.Body, depth + 1);
                        }
                        break;
                    case LineSpec line when line.TextMale != line.TextFemale:
                        sb.AppendLine($"{pad}{line.Speaker}: {line.TextMale}   /   (female) {line.TextFemale}");
                        break;
                    default:
                        sb.AppendLine($"{pad}{item}");
                        break;
                }
            }
        }
    }

    public class SpeakerSpec
    {
        /// <summary>Name as listed, e.g. "Kaidan Alenko" or "Unnamed Nexxus \"grunt\"".</summary>
        public string Name { get; set; }

        /// <summary>Only speaks if in the squad.</summary>
        public bool SquadDependent { get; set; }

        /// <summary>Only speaks depending on an earlier choice.</summary>
        public bool ChoiceDependent { get; set; }

        /// <summary>The page says this speaker's lines are missing.</summary>
        public bool Missing { get; set; }
    }

    /// <summary>Base for everything that can appear in a conversation body.</summary>
    public abstract class SpecItem
    {
        public static IEnumerable<SpecItem> Flatten(IEnumerable<SpecItem> items)
        {
            foreach (var item in items)
            {
                yield return item;
                IEnumerable<List<SpecItem>> children = item switch
                {
                    ChoiceSpec choice => choice.Options.Select(o => o.Body),
                    VariantGroupSpec group => group.Variants.Select(v => v.Body),
                    _ => Enumerable.Empty<List<SpecItem>>()
                };
                foreach (var child in children)
                {
                    foreach (var nested in Flatten(child))
                    {
                        yield return nested;
                    }
                }
            }
        }
    }

    /// <summary>One spoken line: <c>'''Speaker''': text</c>.</summary>
    public class LineSpec : SpecItem
    {
        /// <summary>Speaker as written on the line, e.g. "Gregor", "Shepard", "Kaidan".</summary>
        public string Speaker { get; set; }

        /// <summary>Text with wiki markup removed. Gendered pieces like "[his/her]" are kept as written.</summary>
        public string Text { get; set; }

        /// <summary>Text for a male Shepard (with "[his/her]" resolved to "his"). Same as Text when there is no gendered piece.</summary>
        public string TextMale { get; set; }

        /// <summary>Text for a female Shepard.</summary>
        public string TextFemale { get; set; }

        /// <summary>The page marks this line "(Missing)": no text or audio survives.</summary>
        public bool IsMissing { get; set; }

        public bool IsPlayer => Speaker is "Shepard" or "Commander Shepard";

        public override string ToString() => $"{Speaker}: {(IsMissing ? "(Missing)" : Text)}";
    }

    /// <summary>A stage note in italics that isn't a return or a requirement, e.g. "(Opens store screen)".</summary>
    public class NoteSpec : SpecItem
    {
        public string Text { get; set; }
        public override string ToString() => $"({Text})";
    }

    public enum ReturnTarget
    {
        /// <summary>"(Return to overarching choice)": back to the wheel this sub-wheel was opened from.</summary>
        OverarchingChoice,
        /// <summary>"(Return to last choice)": back to the most recent wheel.</summary>
        LastChoice
    }

    /// <summary>The conversation loops back to an earlier wheel here.</summary>
    public class ReturnSpec : SpecItem
    {
        public ReturnTarget Target { get; set; }
        public override string ToString() => $"(Return to {Target})";
    }

    public enum SkillRequirement
    {
        Charm,
        Intimidate
    }

    /// <summary>"This option is only selectable if the player has a certain level in Charm/Intimidate".</summary>
    public class RequirementSpec : SpecItem
    {
        public SkillRequirement Skill { get; set; }
        public override string ToString() => $"(Requires {Skill})";
    }

    /// <summary>A plot change listed in a "Data" box, e.g. LE1.Global_Plots.Global_Plot_01.Set_Met_Gregor_True.</summary>
    public class PlotDataSpec : SpecItem
    {
        /// <summary>"trigger" or "require", as the page words it.</summary>
        public string Verb { get; set; }

        /// <summary>Full plot path with markup removed.</summary>
        public string PlotPath { get; set; }

        public override string ToString() => $"[{Verb} {PlotPath}]";
    }

    /// <summary>
    /// A position on the dialogue wheel, from the page's wheeltabber CSS class (cha, inv, int, par, neu, ren).
    /// These are positions, named after what usually sits there; they are not requirements
    /// (e.g. a plain "Wait." option can sit in the Charm slot). Skill gates are <see cref="RequirementSpec"/>.
    /// Left side: Charm (top), Investigate (middle), Intimidate (bottom).
    /// Right side: Paragon (top), Neutral (middle), Renegade (bottom).
    /// </summary>
    public enum WheelSlot
    {
        Unknown,
        Charm,
        Investigate,
        Intimidate,
        Paragon,
        Neutral,
        Renegade
    }

    /// <summary>A dialogue wheel: the player picks one option.</summary>
    public class ChoiceSpec : SpecItem
    {
        public List<ChoiceOptionSpec> Options { get; } = new();

        /// <summary>Raw CSS class, e.g. "cha-int-neu col-cha col-int".</summary>
        public string WheelClass { get; set; }

        public override string ToString() => $"Wheel[{string.Join(", ", Options.Select(o => $"{o.Slot}:{o.Paraphrase}"))}]";
    }

    public class ChoiceOptionSpec
    {
        /// <summary>The wheel text, e.g. "Says who?".</summary>
        public string Paraphrase { get; set; }

        public WheelSlot Slot { get; set; }

        /// <summary>The option is drawn in Charm/Intimidate colour on the page.</summary>
        public bool IsColored { get; set; }

        /// <summary>What happens after picking it. Usually Shepard's full line, then the response.</summary>
        public List<SpecItem> Body { get; } = new();

        /// <summary>The option only returns to an earlier wheel ("Return").</summary>
        public bool IsReturnOnly => Body.Count == 1 && Body[0] is ReturnSpec;

        public SkillRequirement? Requirement => Body.OfType<RequirementSpec>().FirstOrDefault()?.Skill;
    }

    public enum VariantKind
    {
        /// <summary>Tabs labelled "Squadmate: Kaidan", "Garrus", ...: the line depends on who is in the party.</summary>
        Squadmate,
        /// <summary>Tabs labelled e.g. "Kaidan: Present" / "Not present", or "Outcome: ...": depends on game state.</summary>
        State
    }

    /// <summary>Alternative versions of the same moment; the game plays exactly one.</summary>
    public class VariantGroupSpec : SpecItem
    {
        public VariantKind Kind { get; set; }

        /// <summary>What the variants depend on: "Squadmate", "Kaidan", "Outcome", ...</summary>
        public string Subject { get; set; }

        public List<VariantSpec> Variants { get; } = new();

        public override string ToString() => $"{Subject}?[{string.Join(" | ", Variants.Select(v => v.Label))}]";
    }

    public class VariantSpec
    {
        /// <summary>The tab's label with the subject removed, e.g. "Kaidan" or "Not present".</summary>
        public string Label { get; set; }

        public List<SpecItem> Body { get; } = new();
    }
}
