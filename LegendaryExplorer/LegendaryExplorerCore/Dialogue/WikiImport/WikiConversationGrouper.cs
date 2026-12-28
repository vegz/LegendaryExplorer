using System;
using System.Collections.Generic;
using System.Linq;

namespace LegendaryExplorerCore.Dialogue.WikiImport
{
    /// <summary>
    /// One conversation to build: every wiki section with the same conversation name,
    /// e.g. "gbl01_gregor (1)" and "gbl01_gregor (2)", with one start node per part.
    /// </summary>
    public class ConversationPlan
    {
        /// <summary>Conversation name, e.g. "gbl01_gregor".</summary>
        public string Name { get; set; }

        /// <summary>One per start node, in part order.</summary>
        public List<ConversationStart> Starts { get; } = new();

        /// <summary>Every audio bank named by any part.</summary>
        public List<string> AudioBanks { get; } = new();

        /// <summary>Every speaker listed by any part (by name, first listing wins).</summary>
        public List<SpeakerSpec> Speakers { get; } = new();

        public IEnumerable<string> Warnings => Starts.SelectMany(s => s.Source.Warnings.Select(w => $"{s.Source.Heading}: {w}"));
    }

    /// <summary>One start node of a <see cref="ConversationPlan"/>.</summary>
    public class ConversationStart
    {
        /// <summary>Part number from the heading; null for a section without one.</summary>
        public int? Part { get; set; }

        /// <summary>The section this start came from.</summary>
        public ConversationSpec Source { get; set; }

        /// <summary>What plays from this start node. For a shared section (see <see cref="WikiConversationGrouper"/>) only this conversation's lines.</summary>
        public List<SpecItem> Body { get; } = new();
    }

    /// <summary>
    /// Turns parsed wiki sections into the conversations to build.
    /// </summary>
    public static class WikiConversationGrouper
    {
        /// <summary>
        /// Groups sections by conversation name. Parts of one conversation ("name (1)", "name (2)") become
        /// start nodes of a single conversation, ordered by part. A section that names several conversations
        /// ("gbl01_gregor / gbl01_jered") gives each conversation the top-level lines whose speaker matches the
        /// end of its name (Gregor → gbl01_gregor); anything it can't place goes to the first name.
        /// </summary>
        public static List<ConversationPlan> Group(IEnumerable<ConversationSpec> specs)
        {
            var plans = new List<ConversationPlan>();
            var byName = new Dictionary<string, ConversationPlan>(StringComparer.OrdinalIgnoreCase);

            foreach (ConversationSpec spec in specs)
            {
                if (spec.ConversationNames.Count == 0)
                    continue;

                foreach ((string name, List<SpecItem> body) in SplitByConversation(spec))
                {
                    if (!byName.TryGetValue(name, out ConversationPlan plan))
                    {
                        plan = new ConversationPlan { Name = name };
                        byName[name] = plan;
                        plans.Add(plan);
                    }

                    var start = new ConversationStart { Part = spec.Part, Source = spec };
                    start.Body.AddRange(body);
                    plan.Starts.Add(start);

                    foreach (string bank in spec.AudioBanks.Where(b => !plan.AudioBanks.Contains(b, StringComparer.OrdinalIgnoreCase)))
                        plan.AudioBanks.Add(bank);
                    foreach (SpeakerSpec speaker in spec.Speakers.Where(s => plan.Speakers.All(p => p.Name != s.Name)))
                        plan.Speakers.Add(speaker);
                }
            }

            foreach (ConversationPlan plan in plans)
            {
                // Numbered parts in order; a section without a part number keeps its page position after them
                var ordered = plan.Starts
                    .Select((start, index) => (start, index))
                    .OrderBy(x => x.start.Part ?? int.MaxValue)
                    .ThenBy(x => x.index)
                    .Select(x => x.start)
                    .ToList();
                plan.Starts.Clear();
                plan.Starts.AddRange(ordered);
            }

            return plans;
        }

        private static IEnumerable<(string name, List<SpecItem> body)> SplitByConversation(ConversationSpec spec)
        {
            if (spec.ConversationNames.Count == 1)
            {
                yield return (spec.ConversationNames[0], spec.Body.ToList());
                yield break;
            }

            var bodies = spec.ConversationNames.ToDictionary(n => n, _ => new List<SpecItem>(), StringComparer.OrdinalIgnoreCase);
            foreach (SpecItem item in spec.Body)
            {
                string owner = spec.ConversationNames[0];
                if (item is LineSpec line)
                {
                    owner = spec.ConversationNames.FirstOrDefault(n =>
                        n.EndsWith("_" + line.Speaker, StringComparison.OrdinalIgnoreCase)) ?? owner;
                }
                bodies[owner].Add(item);
            }

            foreach (string name in spec.ConversationNames)
            {
                if (bodies[name].Count > 0)
                    yield return (name, bodies[name]);
            }
        }
    }
}
