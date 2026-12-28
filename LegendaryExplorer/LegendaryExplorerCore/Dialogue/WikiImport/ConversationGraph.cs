using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text;

namespace LegendaryExplorerCore.Dialogue.WikiImport
{
    /// <summary>
    /// A conversation as BioConversation nodes, before it is written to a package:
    /// NPC lines are entries, Shepard's lines and wheel choices are replies.
    /// </summary>
    public class ConversationGraph
    {
        public string Name { get; set; }
        public string Bank { get; set; }
        public List<GraphEntry> Entries { get; } = new();
        public List<GraphReply> Replies { get; } = new();
        public List<GraphStart> Starts { get; } = new();
        public List<string> Warnings { get; } = new();

        /// <summary>Things the builder could not fill in and left for you to set, e.g. squad conditionals.</summary>
        public List<string> ToDo { get; } = new();

        /// <summary>
        /// Context bools the graph uses (see <see cref="MergeContextWheels"/>): for each, where it's set, for the report. The writer gives each a
        /// plot bool and the transitions setting it.
        /// </summary>
        public List<string> Contexts { get; } = new();

        internal GraphEntry NewEntry(string speaker, int strRef, string text)
        {
            var entry = new GraphEntry { Index = Entries.Count, Speaker = speaker, StrRef = strRef, Text = text };
            Entries.Add(entry);
            return entry;
        }

        internal GraphReply NewReply(int strRef, string text, bool autoContinue)
        {
            var reply = new GraphReply { Index = Replies.Count, StrRef = strRef, Text = text, AutoContinue = autoContinue };
            Replies.Add(reply);
            return reply;
        }

        /// <summary>Every string ID spoken by each speaker (wiki names), for audio and FaceFX.</summary>
        public Dictionary<string, SortedSet<int>> SpokenStrRefs()
        {
            var result = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase);
            void Add(string speaker, int strRef)
            {
                if (strRef <= 0 || speaker == null) return;
                if (!result.TryGetValue(speaker, out var set))
                    result[speaker] = set = new SortedSet<int>();
                set.Add(strRef);
            }
            foreach (var e in Entries) Add(e.Speaker, e.StrRef);
            foreach (var r in Replies) Add(GraphReply.PlayerSpeaker, r.StrRef);
            return result;
        }

        /// <summary>
        /// Merges entries and replies that play out identically, so that options which lead into the same lines share nodes, as in
        /// BioWare's own conversations. This is a graph minimization (partition refinement): nodes start grouped by their own content
        /// (speaker, line, condition, transition, wheel labels) and groups split until every node in a group links to the same groups,
        /// in the same order. Nodes still grouped together can't be told apart however the conversation goes, so each group becomes one
        /// node. Unlike merging from the ends backwards, this also merges identical wheels whose branches return to the wheel itself
        /// (both wheels and all their branches), which is how the same investigate options asked from two places come out.
        /// Returns how many nodes were removed.
        /// </summary>
        public int MergeDuplicates()
        {
            int nEntries = Entries.Count, nReplies = Replies.Count;
            if (nEntries + nReplies == 0) return 0;

            // Node ids: entries 0..nEntries-1, replies nEntries..
            int total = nEntries + nReplies;
            var classOf = new int[total];

            // Initial groups: a node's own content. A choice reply with no line (a missing one) is kept apart: two of them aren't
            // known to be the same line
            var initial = new Dictionary<string, int>();
            int ClassFor(string key)
            {
                if (!initial.TryGetValue(key, out int c))
                {
                    c = initial.Count;
                    initial[key] = c;
                }
                return c;
            }
            for (int i = 0; i < nEntries; i++)
            {
                GraphEntry e = Entries[i];
                string labels = string.Join(";", e.Links.Select(l => $"{l.Paraphrase}/{l.Slot}/{l.Requirement}"));
                classOf[i] = ClassFor($"E|{e.Speaker}|{e.StrRef}|{e.Text}|{e.TextFemale}|{e.Condition}|{e.TransitionPath}|{e.Gate}|{e.SetsContext}|{e.Links.Count}|{labels}");
            }
            for (int i = 0; i < nReplies; i++)
            {
                GraphReply r = Replies[i];
                classOf[nEntries + i] = r.StrRef > 0 || r.AutoContinue
                    ? ClassFor($"R|{r.StrRef}|{r.Text}|{r.TextFemale}|{r.AutoContinue}|{r.TransitionPath}|{r.Requirement}|{r.Gate}|{r.SetsContext}|{r.EntryIndices.Count}")
                    : ClassFor($"R|missing|{i}");
            }
            int classCount = initial.Count;

            // Refine: a node's group plus its targets' groups, in order, until no group splits
            while (true)
            {
                var refined = new Dictionary<string, int>();
                var next = new int[total];
                for (int i = 0; i < total; i++)
                {
                    IEnumerable<int> targets = i < nEntries
                        ? Entries[i].Links.Select(l => classOf[nEntries + l.ReplyIndex])
                        : Replies[i - nEntries].EntryIndices.Select(t => classOf[t]);
                    string key = $"{classOf[i]}:{string.Join(",", targets)}";
                    if (!refined.TryGetValue(key, out int c))
                    {
                        c = refined.Count;
                        refined[key] = c;
                    }
                    next[i] = c;
                }
                classOf = next;
                if (refined.Count == classCount) break;
                classCount = refined.Count;
            }

            // Each group becomes its first node
            var firstOfClass = new Dictionary<int, int>();
            var entryRedirect = new int[nEntries];
            var replyRedirect = new int[nReplies];
            for (int i = 0; i < total; i++)
            {
                if (!firstOfClass.TryGetValue(classOf[i], out int keep))
                {
                    keep = i;
                    firstOfClass[classOf[i]] = i;
                }
                if (i < nEntries) entryRedirect[i] = keep;
                else replyRedirect[i - nEntries] = keep - nEntries;
            }
            if (firstOfClass.Count == total) return 0;
            return Compact(entryRedirect, replyRedirect);
        }

        /// <summary>Applies redirects, drops redirected nodes and renumbers everything.</summary>
        private int Compact(int[] entryRedirect, int[] replyRedirect)
        {
            // New indices for the nodes that stay
            var newEntryIndex = new int[Entries.Count];
            var keptEntries = new List<GraphEntry>();
            for (int i = 0; i < Entries.Count; i++)
            {
                if (entryRedirect[i] == i)
                {
                    newEntryIndex[i] = keptEntries.Count;
                    keptEntries.Add(Entries[i]);
                }
            }
            for (int i = 0; i < Entries.Count; i++)
                newEntryIndex[i] = newEntryIndex[entryRedirect[i]];

            var newReplyIndex = new int[Replies.Count];
            var keptReplies = new List<GraphReply>();
            for (int i = 0; i < Replies.Count; i++)
            {
                if (replyRedirect[i] == i)
                {
                    newReplyIndex[i] = keptReplies.Count;
                    keptReplies.Add(Replies[i]);
                }
            }
            for (int i = 0; i < Replies.Count; i++)
                newReplyIndex[i] = newReplyIndex[replyRedirect[i]];

            // Links may be shared between a wheel's hub and the entries before it: renumber each list once
            var seenLinkLists = new HashSet<List<GraphLink>>(ReferenceEqualityComparer.Instance);
            foreach (GraphEntry e in keptEntries)
            {
                if (seenLinkLists.Add(e.Links))
                {
                    foreach (GraphLink link in e.Links)
                        link.ReplyIndex = newReplyIndex[link.ReplyIndex];
                }
            }
            foreach (GraphReply r in keptReplies)
            {
                var targets = r.EntryIndices.Select(i => newEntryIndex[i]).Distinct().ToList();
                r.EntryIndices.Clear();
                r.EntryIndices.AddRange(targets);
            }
            foreach (GraphStart s in Starts)
                s.EntryIndex = newEntryIndex[s.EntryIndex];

            int removed = Entries.Count - keptEntries.Count + Replies.Count - keptReplies.Count;
            Entries.Clear();
            Entries.AddRange(keptEntries);
            Replies.Clear();
            Replies.AddRange(keptReplies);
            for (int i = 0; i < Entries.Count; i++) Entries[i].Index = i;
            for (int i = 0; i < Replies.Count; i++) Replies[i].Index = i;
            return removed;
        }

        /// <summary>A copy of the graph, sharing link lists where this one does (a wheel's hub and the entries that show its wheel)</summary>
        private ConversationGraph Clone()
        {
            var copy = new ConversationGraph { Name = Name, Bank = Bank };
            copy.Warnings.AddRange(Warnings);
            copy.ToDo.AddRange(ToDo);
            copy.Contexts.AddRange(Contexts);
            var lists = new Dictionary<List<GraphLink>, List<GraphLink>>(ReferenceEqualityComparer.Instance);
            foreach (GraphEntry e in Entries)
            {
                if (!lists.TryGetValue(e.Links, out var links))
                {
                    links = e.Links.Select(l => new GraphLink { ReplyIndex = l.ReplyIndex, Paraphrase = l.Paraphrase, Slot = l.Slot, Requirement = l.Requirement }).ToList();
                    lists[e.Links] = links;
                }
                copy.Entries.Add(new GraphEntry
                {
                    Index = e.Index, Speaker = e.Speaker, StrRef = e.StrRef, Text = e.Text, TextFemale = e.TextFemale, Links = links,
                    Condition = e.Condition, TransitionPath = e.TransitionPath, Gate = e.Gate, SetsContext = e.SetsContext
                });
            }
            foreach (GraphReply r in Replies)
            {
                var reply = new GraphReply
                {
                    Index = r.Index, StrRef = r.StrRef, Text = r.Text, TextFemale = r.TextFemale, AutoContinue = r.AutoContinue,
                    TransitionPath = r.TransitionPath, Requirement = r.Requirement, Gate = r.Gate, SetsContext = r.SetsContext
                };
                reply.EntryIndices.AddRange(r.EntryIndices);
                copy.Replies.Add(reply);
            }
            foreach (GraphStart s in Starts)
                copy.Starts.Add(new GraphStart { Label = s.Label, EntryIndex = s.EntryIndex });
            return copy;
        }

        private void CopyFrom(ConversationGraph other)
        {
            Entries.Clear();
            Entries.AddRange(other.Entries);
            Replies.Clear();
            Replies.AddRange(other.Replies);
            Starts.Clear();
            Starts.AddRange(other.Starts);
            Contexts.Clear();
            Contexts.AddRange(other.Contexts);
        }

        /// <summary>The same wheel, as far as the player sees it: options with the same labels, slots and requirements</summary>
        private static string WheelSignature(GraphEntry hub) =>
            string.Join(";", hub.Links.Select(l => $"{l.Paraphrase}/{l.Slot}/{l.Requirement}"));

        /// <summary>
        /// Merges wheels that offer the same options but whose branches aren't all identical (so <see cref="MergeDuplicates"/> keeps them
        /// apart), so no line is built twice. The branches are merged where they match; where they differ, both versions are kept and
        /// gated on a context bool, which the lines leading into each wheel set (true for the first wheel, false for the second), so the
        /// conversation still plays as the wiki has it. A pair that can't be gated cleanly (a node already has a condition or a plot
        /// transition where a gate or set is needed, or a start is the wheel itself) is left as it was. Returns how many pairs were merged.
        /// </summary>
        public int MergeContextWheels()
        {
            int merged = 0;
            var tried = new HashSet<(int, int)>();
            while (true)
            {
                // Pairs of entries with the same line and the same wheel. The one that leads to the most is tried first: the duplication
                // starts there, and merging it merges the pairs under it too
                (int a, int b)? pair = null;
                int bestReach = -1;
                var wheels = Entries.Where(e => e.Links.Count > 1).ToList();
                var reach = new Dictionary<int, int>();
                int Reach(int e) => reach.TryGetValue(e, out int n) ? n : reach[e] = Reachable(e).Count;
                foreach (var group in wheels.GroupBy(e => $"{e.Speaker}|{e.StrRef}|{e.Text}|{e.TextFemale}|{e.Condition}|{e.TransitionPath}|{e.Gate}|{e.SetsContext}|{WheelSignature(e)}"))
                {
                    var list = group.OrderBy(e => e.Index).ToList();
                    for (int i = 0; i < list.Count; i++)
                    for (int j = i + 1; j < list.Count; j++)
                    {
                        if (ReferenceEquals(list[i].Links, list[j].Links) || tried.Contains((list[i].Index, list[j].Index))) continue;
                        int n = Reach(list[i].Index) + Reach(list[j].Index);
                        if (n > bestReach)
                        {
                            bestReach = n;
                            pair = (list[i].Index, list[j].Index);
                        }
                    }
                }
                if (pair is not { } p) break;
                tried.Add(p);

                var attempt = Clone();
                if (attempt.TryMergeContextPair(p.a, p.b, out string why))
                {
                    attempt.MergeDuplicates();
                    CopyFrom(attempt);
                    tried.Clear(); // (indices changed)
                    merged++;
                }
                else
                {
                    Warnings.Add($"Wheels E{p.a} and E{p.b} offer the same options but were left separate: {why}");
                }
            }
            return merged;
        }

        private bool TryMergeContextPair(int hubA, int hubB, out string why)
        {
            why = null;
            int context = Contexts.Count;
            int nEntries = Entries.Count, nReplies = Replies.Count;

            // What each wheel leads to, and what leads into it from outside that
            HashSet<int> regionA = Reachable(hubA), regionB = Reachable(hubB);
            if (regionA.Contains(hubB) || regionB.Contains(hubA))
            {
                why = "one leads to the other";
                return false;
            }
            if (Starts.Any(s => s.EntryIndex == hubA || s.EntryIndex == hubB))
            {
                why = "a conversation start is one of the wheels itself, so nothing before it can set which one it is";
                return false;
            }

            var entryRedirect = Enumerable.Range(0, nEntries).ToArray();
            var replyRedirect = Enumerable.Range(0, nReplies).ToArray();
            var entryMemo = new Dictionary<(int, int), int>();
            // Option lists already merged: a wheel's list is shared by the lines that show the wheel (and return to it)
            var listsMerged = new HashSet<(List<GraphLink>, List<GraphLink>)>();
            var replyMemo = new Dictionary<(int, int), int>();
            string failure = null;

            bool SameEntry(GraphEntry x, GraphEntry y) =>
                x.Speaker == y.Speaker && x.StrRef == y.StrRef && x.Text == y.Text && x.TextFemale == y.TextFemale && x.Condition == y.Condition &&
                x.TransitionPath == y.TransitionPath && Equals(x.Gate, y.Gate) && Equals(x.SetsContext, y.SetsContext) && x.Links.Count == y.Links.Count &&
                x.Links.Zip(y.Links).All(l => l.First.Paraphrase == l.Second.Paraphrase && l.First.Slot == l.Second.Slot && l.First.Requirement == l.Second.Requirement);
            bool SameReply(GraphReply x, GraphReply y) =>
                x.StrRef == y.StrRef && x.Text == y.Text && x.TextFemale == y.TextFemale && x.AutoContinue == y.AutoContinue &&
                x.TransitionPath == y.TransitionPath && x.Requirement == y.Requirement && Equals(x.Gate, y.Gate) && Equals(x.SetsContext, y.SetsContext) &&
                x.EntryIndices.Count == y.EntryIndices.Count && (x.StrRef > 0 || x.AutoContinue);

            // How many places lead to a node: one that plays from elsewhere too can't be gated where it is
            int EntryUses(int entry) => Replies.Count(r => r.EntryIndices.Contains(entry)) + Starts.Count(st => st.EntryIndex == entry);

            // An entry that plays only in one context. One with a condition of its own (a henchman line), or that plays from elsewhere
            // too, gets a blank gate entry in front of it
            int GatedEntry(int entry, bool value)
            {
                GraphEntry e = Entries[entry];
                if (e.Gate == null && e.Condition == null && !LooksConditional(e) && EntryUses(entry) <= 1)
                {
                    e.Gate = new ContextBoolUse(context, value);
                    return entry;
                }
                GraphEntry gate = NewEntry(null, 0, null);
                gate.Gate = new ContextBoolUse(context, value);
                GraphReply pass = NewReply(0, null, true);
                pass.EntryIndices.Add(entry);
                gate.Links = new List<GraphLink> { new() { ReplyIndex = pass.Index } };
                return gate.Index;
            }
            var gatedReplies = new List<int>();
            bool GateReply(int reply, bool value)
            {
                GraphReply r = Replies[reply];
                if (Equals(r.Gate, new ContextBoolUse(context, value)))
                    return true; // (the same differing option on another of the merged wheels)
                if (r.Gate != null)
                {
                    failure ??= $"the option R{reply} is already gated";
                    return false;
                }
                r.Gate = new ContextBoolUse(context, value);
                gatedReplies.Add(reply);
                return true;
            }

            int MergeEntries(int a, int b)
            {
                if (a == b) return a;
                if (entryMemo.TryGetValue((a, b), out int done)) return done;
                GraphEntry ea = Entries[a], eb = Entries[b];
                if (!SameEntry(ea, eb)) return -1;
                entryMemo[(a, b)] = a;
                entryRedirect[b] = a;
                if (ReferenceEquals(ea.Links, eb.Links) || !listsMerged.Add((ea.Links, eb.Links)))
                    return a;
                // Options in order; a pair of options that differ become both, each shown in its own context
                var bLinks = eb.Links.ToList();
                var merged = new List<GraphLink>();
                for (int i = 0; i < ea.Links.Count; i++)
                {
                    GraphLink la = ea.Links[i], lb = bLinks[i];
                    int r = MergeReplies(la.ReplyIndex, lb.ReplyIndex);
                    if (r >= 0)
                    {
                        la.ReplyIndex = r;
                        merged.Add(la);
                    }
                    else
                    {
                        GateReply(la.ReplyIndex, true);
                        GateReply(lb.ReplyIndex, false);
                        merged.Add(la);
                        merged.Add(new GraphLink { ReplyIndex = lb.ReplyIndex, Paraphrase = lb.Paraphrase, Slot = lb.Slot, Requirement = lb.Requirement });
                    }
                }
                ea.Links.Clear();
                ea.Links.AddRange(merged);
                return a;
            }

            int MergeReplies(int a, int b)
            {
                if (a == b) return a;
                if (replyMemo.TryGetValue((a, b), out int done)) return done;
                GraphReply ra = Replies[a], rb = Replies[b];
                if (!SameReply(ra, rb)) return -1;
                replyMemo[(a, b)] = a;
                replyRedirect[b] = a;
                var targets = new List<int>();
                for (int i = 0; i < ra.EntryIndices.Count; i++)
                {
                    int ta = ra.EntryIndices[i], tb = rb.EntryIndices[i];
                    int t = MergeEntries(ta, tb);
                    if (t >= 0)
                    {
                        targets.Add(t);
                    }
                    else
                    {
                        // The first that passes plays: this context's version, else the other's
                        targets.Add(GatedEntry(ta, true));
                        targets.Add(GatedEntry(tb, false));
                    }
                }
                ra.EntryIndices.Clear();
                ra.EntryIndices.AddRange(targets);
                return a;
            }

            // Lines leading into each wheel from outside it set the context: replies that go to the hub, and entries that show its wheel
            List<(bool isEntry, int index)> Into(int hub, HashSet<int> region)
            {
                var into = new List<(bool, int)>();
                for (int i = 0; i < nReplies; i++)
                {
                    if (Replies[i].EntryIndices.Contains(hub) && !RegionHasReply(region, i))
                        into.Add((false, i));
                }
                for (int i = 0; i < nEntries; i++)
                {
                    if (i != hub && ReferenceEquals(Entries[i].Links, Entries[hub].Links) && !region.Contains(i))
                        into.Add((true, i));
                }
                return into;
            }
            var intoA = Into(hubA, regionA);
            var intoB = Into(hubB, regionB);
            if (intoA.Count == 0 || intoB.Count == 0)
            {
                why = "nothing outside one of the wheels leads into it, so there's nowhere to set which one it is";
                return false;
            }
            foreach (var (isEntry, index) in intoA.Concat(intoB))
            {
                string transition = isEntry ? Entries[index].TransitionPath : Replies[index].TransitionPath;
                ContextBoolUse sets = isEntry ? Entries[index].SetsContext : Replies[index].SetsContext;
                if (transition != null || sets != null)
                {
                    why = $"{(isEntry ? "E" : "R")}{index}, which leads into one of them, already has a plot transition";
                    return false;
                }
            }
            var bHubLinks = Entries[hubB].Links;

            if (MergeEntries(hubA, hubB) < 0)
            {
                why = "they differ";
                return false;
            }
            if (failure != null)
            {
                why = failure;
                return false;
            }

            // A gated option may only be offered where the bool is always set: inside the merged wheels' branches (not where both
            // contexts' branches meet again without having been merged), and on the lines that set it
            var allowed = new HashSet<int>(regionA.Union(regionB).Except(regionA.Intersect(regionB)));
            allowed.UnionWith(entryMemo.Keys.Select(k => k.Item1));
            allowed.UnionWith(intoA.Concat(intoB).Where(x => x.isEntry).Select(x => x.index));
            foreach (int reply in gatedReplies)
            {
                for (int i = 0; i < nEntries; i++)
                {
                    if (entryRedirect[i] != i || allowed.Contains(i)) continue;
                    if (Entries[i].Links.Any(l => l.ReplyIndex == reply) || (ReferenceEquals(Entries[i].Links, bHubLinks) && Entries[hubA].Links.Any(l => l.ReplyIndex == reply)))
                    {
                        why = $"the option R{reply} differs between the wheels and is also offered at E{i}, outside them, where it can't be gated";
                        return false;
                    }
                }
            }

            foreach (var (isEntry, index) in intoA)
            {
                if (isEntry) Entries[index].SetsContext = new ContextBoolUse(context, true);
                else Replies[index].SetsContext = new ContextBoolUse(context, true);
            }
            foreach (var (isEntry, index) in intoB)
            {
                if (isEntry) Entries[index].SetsContext = new ContextBoolUse(context, false);
                else Replies[index].SetsContext = new ContextBoolUse(context, false);
            }
            // Entries that showed the second wheel now show the merged one
            foreach (GraphEntry e in Entries)
            {
                if (ReferenceEquals(e.Links, bHubLinks)) e.Links = Entries[hubA].Links;
            }

            // (gate entries and replies added since are kept: extend the redirects)
            var er = Enumerable.Range(0, Entries.Count).ToArray();
            Array.Copy(entryRedirect, er, nEntries);
            var rr = Enumerable.Range(0, Replies.Count).ToArray();
            Array.Copy(replyRedirect, rr, nReplies);
            Contexts.Add($"E{hubA}/E{hubB}");
            Compact(er, rr);
            return true;
        }

        /// <summary>Henchman lines get the squad conditional from the writer: they can't take a gate too</summary>
        private static bool LooksConditional(GraphEntry e) => e.Speaker != null && LE1ConversationWriter.SquadmateTags.ContainsKey(e.Speaker);

        private bool RegionHasReply(HashSet<int> entryRegion, int reply) =>
            Entries.Where(e => entryRegion.Contains(e.Index)).Any(e => e.Links.Any(l => l.ReplyIndex == reply));

        /// <summary>
        /// Lays the conversation out the way BioWare's own are: each line is one node, however many encounters or branches it's
        /// heard in. Every reply with the same line is one reply that all wheels offering it share (so the investigate options and
        /// their answers exist once), and every entry with the same line is one entry. Where the encounters (the conversation's
        /// alternative openings) differ, the difference is a condition on a plot bool, as in vanilla: each opening runs a transition
        /// selecting its encounter's bool, an option only some encounters have is shown only in those, and a reply that leads to
        /// different lines in different encounters goes to the right one by conditions on those lines. Lines that differ within one
        /// encounter, or where a condition can't be added (the line already has one), stay separate. Returns how many nodes were
        /// removed; <see cref="Contexts"/> gets one bool per encounter when any condition is needed.
        /// </summary>
        public int MergeByLine()
        {
            int nE = Entries.Count, nR = Replies.Count;
            if (nE == 0) return 0;
            if (Entries.Any(e => e.Gate != null || e.SetsContext != null) || Replies.Any(r => r.Gate != null || r.SetsContext != null))
                return 0;

            // Encounters: each start, or each line a blank start branches to
            var beforeEntries = new HashSet<int>();
            var beforeReplies = new HashSet<int>();
            var openers = new List<int>();
            foreach (GraphStart s in Starts)
            {
                GraphEntry e = Entries[s.EntryIndex];
                if (e.IsBlank && e.Condition == null && e.TransitionPath == null && e.Links.Count == 1
                    && Replies[e.Links[0].ReplyIndex] is { AutoContinue: true, StrRef: <= 0, TransitionPath: null } r && r.EntryIndices.Count > 1)
                {
                    beforeEntries.Add(e.Index);
                    beforeReplies.Add(r.Index);
                    openers.AddRange(r.EntryIndices);
                }
                else openers.Add(e.Index);
            }
            openers = openers.Distinct().ToList();
            int n = openers.Count;
            if (n < 2 || n > 62) return 0;

            // Which encounters reach each node
            var eCtx = new long[nE];
            var rCtx = new long[nR];
            for (int k = 0; k < n; k++)
            {
                long bit = 1L << k;
                var stack = new Stack<int>();
                stack.Push(openers[k]);
                while (stack.Count > 0)
                {
                    int ei = stack.Pop();
                    if (beforeEntries.Contains(ei) || (eCtx[ei] & bit) != 0) continue;
                    eCtx[ei] |= bit;
                    foreach (GraphLink l in Entries[ei].Links)
                    {
                        int ri = l.ReplyIndex;
                        if (beforeReplies.Contains(ri) || (rCtx[ri] & bit) != 0) continue;
                        rCtx[ri] |= bit;
                        foreach (int t in Replies[ri].EntryIndices) stack.Push(t);
                    }
                }
            }
            var openerSet = openers.ToHashSet();
            var startSet = Starts.Select(s => s.EntryIndex).ToHashSet();
            bool EntryFixed(int i) => beforeEntries.Contains(i) || openerSet.Contains(i) || startSet.Contains(i) || eCtx[i] == 0;
            bool ReplyFixed(int i) => beforeReplies.Contains(i) || rCtx[i] == 0 || (Replies[i].StrRef <= 0 && !Replies[i].AutoContinue);

            string EntryKind(GraphEntry e) => e.Links.Count == 0 ? "end"
                : e.Links.Count == 1 && Replies[e.Links[0].ReplyIndex].AutoContinue ? "auto" : "wheel";

            // Each opening runs its encounter's transition; one with a plot transition of its own can't, so nothing gets a condition
            bool canGate = openers.All(o => Entries[o].TransitionPath == null);
            if (!canGate)
                Warnings.Add("An encounter's opening line has a plot transition of its own, so lines that differ between encounters were kept separate.");
            var splitEntries = new HashSet<int>(); // nodes that must stay as they are
            var splitReplies = new HashSet<int>();
            int[] ce = null, cr = null;
            var entryGates = new Dictionary<int, ContextBoolUse>();
            var replyGates = new Dictionary<int, ContextBoolUse>();
            var newLinks = new Dictionary<int, List<GraphLink>>();
            var newTargets = new Dictionary<int, List<int>>();

            // A condition true in every encounter of must and none of mustNot: none, "encounter k", or "not encounter k"
            bool Predicate(long must, long mustNot, out ContextBoolUse gate)
            {
                gate = null;
                if ((must & mustNot) != 0) return false;
                if (mustNot == 0) return true;
                if (!canGate) return false;
                if (System.Numerics.BitOperations.PopCount((ulong)must) == 1)
                {
                    gate = new ContextBoolUse(System.Numerics.BitOperations.TrailingZeroCount(must), true);
                    return true;
                }
                if (System.Numerics.BitOperations.PopCount((ulong)mustNot) == 1)
                {
                    gate = new ContextBoolUse(System.Numerics.BitOperations.TrailingZeroCount(mustNot), false);
                    return true;
                }
                return false;
            }

            for (int attempt = 0; attempt < 10000; attempt++)
            {
                // Group nodes by line until stable; a group never holds two nodes heard in the same encounter
                ce = Enumerable.Range(0, nE).ToArray();
                cr = Enumerable.Range(0, nR).ToArray();
                for (int round = 0; round < 1000; round++)
                {
                    var eKeys = new string[nE];
                    for (int i = 0; i < nE; i++)
                    {
                        GraphEntry e = Entries[i];
                        if (EntryFixed(i) || splitEntries.Contains(i)) { eKeys[i] = $"u{i}"; continue; }
                        string key = $"E|{e.Speaker}|{e.StrRef}|{e.Text}|{e.TextFemale}|{e.Condition}|{e.TransitionPath}|{EntryKind(e)}";
                        if (e.StrRef <= 0)
                            key += "|" + string.Join(",", e.Links.Select(l => $"{cr[l.ReplyIndex]}/{l.Paraphrase}/{l.Slot}/{l.Requirement}"));
                        eKeys[i] = key;
                    }
                    var rKeys = new string[nR];
                    for (int i = 0; i < nR; i++)
                    {
                        GraphReply r = Replies[i];
                        if (ReplyFixed(i) || splitReplies.Contains(i)) { rKeys[i] = $"u{i}"; continue; }
                        rKeys[i] = r.StrRef > 0
                            ? $"R|{r.StrRef}|{r.Text}|{r.TextFemale}|{r.AutoContinue}|{r.TransitionPath}|{r.Requirement}"
                            : $"Rb|{r.AutoContinue}|{r.TransitionPath}|{string.Join(",", r.EntryIndices.Select(t => ce[t]))}";
                    }
                    int[] Group(string[] keys, long[] ctx)
                    {
                        var result = new int[keys.Length];
                        var groups = new Dictionary<string, List<(int rep, long ctx)>>();
                        for (int i = 0; i < keys.Length; i++)
                        {
                            if (!groups.TryGetValue(keys[i], out var subs)) groups[keys[i]] = subs = new();
                            int s = subs.FindIndex(g => (g.ctx & ctx[i]) == 0);
                            if (s < 0)
                            {
                                subs.Add((i, ctx[i]));
                                result[i] = i;
                            }
                            else
                            {
                                subs[s] = (subs[s].rep, subs[s].ctx | ctx[i]);
                                result[i] = subs[s].rep;
                            }
                        }
                        return result;
                    }
                    int[] nce = Group(eKeys, eCtx), ncr = Group(rKeys, rCtx);
                    bool stable = nce.SequenceEqual(ce) && ncr.SequenceEqual(cr);
                    ce = nce;
                    cr = ncr;
                    if (stable) break;
                }

                // What each group needs: the union of its members' links / targets, and conditions where members differ
                entryGates.Clear(); replyGates.Clear(); newLinks.Clear(); newTargets.Clear();
                var classCtxE = new Dictionary<int, long>();
                var classCtxR = new Dictionary<int, long>();
                for (int i = 0; i < nE; i++) classCtxE[ce[i]] = classCtxE.GetValueOrDefault(ce[i]) | eCtx[i];
                for (int i = 0; i < nR; i++) classCtxR[cr[i]] = classCtxR.GetValueOrDefault(cr[i]) | rCtx[i];

                var replyNeeds = new Dictionary<int, (long must, long mustNot, List<int> fromEntries)>();
                foreach (var grp in Enumerable.Range(0, nE).GroupBy(i => ce[i]))
                {
                    var members = grp.ToList();
                    var order = new List<int>();
                    var offered = new Dictionary<int, long>();
                    var label = new Dictionary<int, GraphLink>();
                    foreach (int m in members)
                    {
                        // An option only some members have goes where they have it: after the option before it
                        int at = 0;
                        foreach (GraphLink l in Entries[m].Links)
                        {
                            int rc = cr[l.ReplyIndex];
                            if (!offered.ContainsKey(rc))
                            {
                                order.Insert(at, rc);
                                label[rc] = l;
                            }
                            at = order.IndexOf(rc) + 1;
                            offered[rc] = offered.GetValueOrDefault(rc) | eCtx[m];
                        }
                    }
                    long all = classCtxE[grp.Key];
                    foreach (int rc in order)
                    {
                        var need = replyNeeds.GetValueOrDefault(rc, (must: 0L, mustNot: 0L, fromEntries: new List<int>()));
                        need.fromEntries.Add(grp.Key);
                        replyNeeds[rc] = (need.must | offered[rc], need.mustNot | (all & ~offered[rc]), need.fromEntries);
                    }
                    if (members.Count > 1)
                        newLinks[grp.Key] = order.Select(rc => new GraphLink { ReplyIndex = rc, Paraphrase = label[rc].Paraphrase, Slot = label[rc].Slot, Requirement = label[rc].Requirement }).ToList();
                }
                // A reply's targets: (target group, encounters it's reached in)
                var entryNeeds = new Dictionary<int, (long must, long mustNot, List<int> fromReplies)>();
                foreach (int s in startSet)
                    entryNeeds[ce[s]] = (eCtx[s] == 0 ? ~0L : eCtx[s], 0L, new List<int>());
                foreach (var grp in Enumerable.Range(0, nR).GroupBy(i => cr[i]))
                {
                    var members = grp.ToList();
                    var lists = members.Select(m => Replies[m].EntryIndices.Select(t => ce[t]).ToList()).ToList();
                    bool same = lists.All(x => x.SequenceEqual(lists[0]));
                    if (same)
                    {
                        foreach (int t in lists[0])
                        {
                            var need = entryNeeds.GetValueOrDefault(t, (must: 0L, mustNot: 0L, fromReplies: new List<int>()));
                            entryNeeds[t] = (need.must | classCtxR[grp.Key] | (beforeReplies.Contains(grp.Key) ? ~0L : 0), need.mustNot, need.fromReplies);
                        }
                        continue;
                    }
                    if (lists.Any(x => x.Count != 1))
                    {
                        foreach (int m in members) splitReplies.Add(m);
                        goto retry;
                    }
                    var order = new List<int>();
                    var reached = new Dictionary<int, long>();
                    for (int j = 0; j < members.Count; j++)
                    {
                        int t = lists[j][0];
                        if (!reached.ContainsKey(t)) order.Add(t);
                        reached[t] = reached.GetValueOrDefault(t) | rCtx[members[j]];
                    }
                    long all = classCtxR[grp.Key];
                    foreach (int t in order)
                    {
                        var need = entryNeeds.GetValueOrDefault(t, (must: 0L, mustNot: 0L, fromReplies: new List<int>()));
                        need.fromReplies.Add(grp.Key);
                        entryNeeds[t] = (need.must | reached[t], need.mustNot | (all & ~reached[t]), need.fromReplies);
                    }
                    newTargets[grp.Key] = order;
                }
                foreach (var (t, need) in entryNeeds)
                {
                    if (need.mustNot == 0) continue;
                    GraphEntry e = Entries[t];
                    if (e.Condition != null || startSet.Contains(t) || openerSet.Contains(t) || !Predicate(need.must, need.mustNot, out var gate))
                    {
                        foreach (int rc in need.fromReplies)
                            for (int i = 0; i < nR; i++) if (cr[i] == rc) splitReplies.Add(i);
                        goto retry;
                    }
                    entryGates[t] = gate;
                }
                foreach (var (rc, need) in replyNeeds)
                {
                    if (need.mustNot == 0) continue;
                    if (!Predicate(need.must, need.mustNot, out var gate))
                    {
                        var members = Enumerable.Range(0, nR).Where(i => cr[i] == rc).ToList();
                        if (members.Count > 1) foreach (int m in members) splitReplies.Add(m);
                        else foreach (int ec in need.fromEntries)
                            for (int i = 0; i < nE; i++) if (ce[i] == ec) splitEntries.Add(i);
                        goto retry;
                    }
                    replyGates[rc] = gate;
                }
                break;
            retry:;
            }

            if (Enumerable.Range(0, nE).All(i => ce[i] == i) && Enumerable.Range(0, nR).All(i => cr[i] == i))
                return 0;

            foreach (var (i, links) in newLinks) Entries[i].Links = links;
            foreach (var (i, targets) in newTargets)
            {
                Replies[i].EntryIndices.Clear();
                Replies[i].EntryIndices.AddRange(targets);
            }
            foreach (var (i, gate) in entryGates) Entries[i].Gate = gate;
            foreach (var (i, gate) in replyGates) Replies[i].Gate = gate;
            Contexts.Clear();
            if (entryGates.Count + replyGates.Count > 0)
            {
                for (int k = 0; k < n; k++)
                {
                    GraphEntry opener = Entries[openers[k]];
                    opener.SetsContext = new ContextBoolUse(k, true);
                    string line = opener.Text ?? (opener.StrRef > 0 ? $"string {opener.StrRef}" : "blank line");
                    if (line.Length > 40) line = line.Substring(0, 40) + "...";
                    Contexts.Add($"encounter {k + 1} (opens with \"{line}\")");
                }
            }
            int removed = Compact(ce, cr);
            removed += MergeDuplicates();
            return removed;
        }

        /// <summary>Entries reachable from <paramref name="start"/></summary>
        private HashSet<int> Reachable(int start)
        {
            var seen = new HashSet<int> { start };
            var stack = new Stack<int>();
            stack.Push(start);
            while (stack.Count > 0)
            {
                GraphEntry e = Entries[stack.Pop()];
                foreach (GraphLink l in e.Links)
                {
                    foreach (int t in Replies[l.ReplyIndex].EntryIndices)
                    {
                        if (seen.Add(t)) stack.Push(t);
                    }
                }
            }
            return seen;
        }

        public string ToOutline()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{Name}: {Entries.Count} entries, {Replies.Count} replies, {Starts.Count} start(s)");
            foreach (var s in Starts)
                sb.AppendLine($"  start {s.Label} -> E{s.EntryIndex}");
            foreach (var e in Entries)
            {
                sb.Append($"  E{e.Index} [{(e.IsBlank ? "blank" : e.Speaker)}] {(e.StrRef > 0 ? e.StrRef.ToString() : "-")} {Trim(e.Text)}");
                if (e.Condition != null) sb.Append($"  IF {e.Condition}");
                if (e.TransitionPath != null) sb.Append($"  SETS {e.TransitionPath}");
                if (e.Gate != null) sb.Append($"  IF context{e.Gate.Context}={e.Gate.Value}");
                if (e.SetsContext != null) sb.Append($"  SETS context{e.SetsContext.Context}={e.SetsContext.Value}");
                sb.AppendLine();
                foreach (var l in e.Links)
                    sb.AppendLine($"      -> R{l.ReplyIndex} {(l.Paraphrase is { Length: > 0 } ? $"[{l.Slot}] \"{l.Paraphrase}\"" : "(auto)")}{(l.Requirement is { } q ? $" needs {q}" : "")}");
            }
            foreach (var r in Replies)
            {
                sb.Append($"  R{r.Index} {(r.AutoContinue ? "auto" : "choice")} {(r.StrRef > 0 ? r.StrRef.ToString() : "-")} {Trim(r.Text)}");
                if (r.TransitionPath != null) sb.Append($"  SETS {r.TransitionPath}");
                if (r.Gate != null) sb.Append($"  IF context{r.Gate.Context}={r.Gate.Value}");
                if (r.SetsContext != null) sb.Append($"  SETS context{r.SetsContext.Context}={r.SetsContext.Value}");
                sb.AppendLine($"  -> {(r.EntryIndices.Count == 0 ? "END" : string.Join(", ", r.EntryIndices.Select(i => "E" + i)))}");
            }
            return sb.ToString();

            static string Trim(string s) => s == null ? "" : s.Length > 60 ? s[..57] + "..." : s;
        }
    }

    public class GraphStart
    {
        /// <summary>"part 1", "part 2", or the section heading.</summary>
        public string Label { get; set; }
        public int EntryIndex { get; set; }
    }

    public class GraphEntry
    {
        public int Index { get; set; }
        /// <summary>Wiki speaker name, or null for a blank entry.</summary>
        public string Speaker { get; set; }
        public int StrRef { get; set; }
        public string Text { get; set; }
        /// <summary>Female-Shepard wording where the wiki gives one (e.g. "[his/her]"); null when the same as <see cref="Text"/>.</summary>
        public string TextFemale { get; set; }
        /// <summary>No spoken line: used to hold a wheel or branch to alternatives.</summary>
        public bool IsBlank => StrRef <= 0 && Speaker == null;
        public List<GraphLink> Links { get; set; } = new();
        /// <summary>When this entry is one of several alternatives, what it depends on ("Squadmate: Kaidan", "Kaidan: Present").</summary>
        public string Condition { get; set; }
        /// <summary>Plot transition from the wiki's Data box, as a plot path.</summary>
        public string TransitionPath { get; set; }
        /// <summary>Plays only when context bool <see cref="Gate"/>.Context is <see cref="Gate"/>.Value (two merged wheels' differing parts)</summary>
        public ContextBoolUse Gate { get; set; }
        /// <summary>Sets context bool <see cref="SetsContext"/>.Context to its Value (a line leading into one of two merged wheels)</summary>
        public ContextBoolUse SetsContext { get; set; }
    }

    /// <summary>A context bool (one per pair of merged wheels: which of them the conversation came in by) and a value of it</summary>
    public record ContextBoolUse(int Context, bool Value);

    public class GraphReply
    {
        public const string PlayerSpeaker = "Shepard";
        public int Index { get; set; }
        public int StrRef { get; set; }
        public string Text { get; set; }
        /// <summary>Female-Shepard wording where the wiki gives one; null when the same as <see cref="Text"/>.</summary>
        public string TextFemale { get; set; }
        /// <summary>Plays without showing the wheel.</summary>
        public bool AutoContinue { get; set; }
        public List<int> EntryIndices { get; } = new();
        public string TransitionPath { get; set; }
        public SkillRequirement? Requirement { get; set; }
        /// <summary>Shown only when this context bool has this value (see <see cref="GraphEntry.Gate"/>)</summary>
        public ContextBoolUse Gate { get; set; }
        /// <summary>Sets this context bool (see <see cref="GraphEntry.SetsContext"/>)</summary>
        public ContextBoolUse SetsContext { get; set; }
    }

    /// <summary>A link from an entry to a reply: one wheel option, or the single automatic continuation.</summary>
    public class GraphLink
    {
        public int ReplyIndex { get; set; }
        public string Paraphrase { get; set; }
        public WheelSlot Slot { get; set; } = WheelSlot.Neutral;
        public SkillRequirement? Requirement { get; set; }
    }

    /// <summary>
    /// Turns a <see cref="ConversationPlan"/> into a <see cref="ConversationGraph"/>, matching every line to its TLK string.
    /// </summary>
    public class ConversationGraphCompiler
    {
        private readonly TlkLineTable Tlk;
        private ConversationGraph Graph;

        /// <summary>String IDs used so far in the innermost squad/state set, so identical lines get different IDs.</summary>
        private HashSet<int> UsedInVariantSet;

        /// <summary>
        /// Merge wheels with the same options whose branches differ, gating the differences on a context bool (see
        /// <see cref="ConversationGraph.MergeContextWheels"/>). Only when the writer can give those bools plot IDs.
        /// </summary>
        public bool MergeContextWheels { get; set; }

        public ConversationGraphCompiler(TlkLineTable tlk)
        {
            Tlk = tlk;
        }

        // What follows a point in the conversation
        private abstract class Next { }
        private sealed class NextEnd : Next { public static readonly NextEnd Instance = new(); }
        private sealed class NextEntries : Next { public List<int> Entries { get; init; } }
        private sealed class NextReplies : Next { public List<GraphLink> Links { get; init; } }
        private sealed class NextWheel : Next { public WheelRef Wheel { get; init; } }

        private sealed class WheelRef
        {
            public List<GraphLink> Links { get; } = new();
            public GraphEntry Hub;
        }

        private GraphEntry HubOf(WheelRef wheel)
        {
            if (wheel.Hub == null)
            {
                wheel.Hub = Graph.NewEntry(null, 0, null);
                wheel.Hub.Links = wheel.Links; // shared: filled as the wheel's options are compiled
            }
            return wheel.Hub;
        }

        public ConversationGraph Compile(ConversationPlan plan)
        {
            Graph = new ConversationGraph { Name = plan.Name, Bank = plan.Name };
            foreach (ConversationStart start in plan.Starts)
            {
                string label = start.Part is { } p ? $"part {p}" : start.Source.Heading;
                if (TryCompileBarks(start.Body, label))
                    continue;
                Next first = CompileSequence(start.Body, NextEnd.Instance, new List<WheelRef>(), out string leftover);
                if (leftover != null)
                    Graph.Warnings.Add($"{label}: plot change '{leftover}' is at the very start and has nothing to attach to.");
                GraphEntry entry = AsSingleEntry(first);
                if (entry == null)
                {
                    Graph.Warnings.Add($"{label}: no lines, start not created.");
                    continue;
                }
                Graph.Starts.Add(new GraphStart { Label = label, EntryIndex = entry.Index });
            }
            Graph.MergeDuplicates();
            if (MergeContextWheels)
                Graph.MergeByLine();
            return Graph;
        }

        /// <summary>
        /// A section that is only squad tabs of one line each (ambient remarks like "This place looks abandoned."):
        /// each set of tabs is a separate moment, so each gets its own start node: a blank owner entry, then an
        /// autocontinue to that moment's squad lines (each with conditional 415), instead of all moments being chained.
        /// </summary>
        private bool TryCompileBarks(List<SpecItem> body, string label)
        {
            var groups = body.Where(i => i is not NoteSpec).ToList();
            if (groups.Count == 0 || !groups.All(i => i is VariantGroupSpec { Kind: VariantKind.Squadmate } g
                    && g.Variants.All(v => v.Body.Count(b => b is LineSpec) == 1
                        && v.Body.All(b => b is LineSpec { IsPlayer: false } or PlotDataSpec or NoteSpec))))
                return false;

            for (int g = 0; g < groups.Count; g++)
            {
                HashSet<int> outerSet = UsedInVariantSet;
                UsedInVariantSet = new HashSet<int>(); // the same words from two squadmates are two strings
                var lines = new List<int>();
                foreach (VariantSpec variant in ((VariantGroupSpec)groups[g]).Variants)
                {
                    Next first = CompileSequence(variant.Body, NextEnd.Instance, new List<WheelRef>(), out string leftover);
                    if (leftover != null)
                        Graph.Warnings.Add($"{label}: plot change '{leftover}' before {variant.Label}'s line has nothing to attach to.");
                    if (first is not NextEntries { Entries.Count: 1 } single)
                        continue;
                    GraphEntry entry = Graph.Entries[single.Entries[0]];
                    string squadmate = LE1ConversationWriter.SquadmateTags.ContainsKey(variant.Label ?? "") ? variant.Label : entry.Speaker;
                    entry.Condition = $"Squadmate: {squadmate}";
                    lines.Add(entry.Index);
                }
                UsedInVariantSet = outerSet;
                if (lines.Count == 0)
                    continue;

                GraphEntry start = AsSingleEntry(new NextEntries { Entries = lines }); // blank owner entry -> autocontinue -> the lines
                string moment = groups.Count > 1 ? $": moment {g + 1}" : "";
                Graph.Starts.Add(new GraphStart { Label = label + moment, EntryIndex = start.Index });
            }
            return true;
        }

        /// <summary>Compiles items back to front. <paramref name="pendingTransition"/> returns a Data box that applies to whatever leads into this sequence.</summary>
        private Next CompileSequence(List<SpecItem> items, Next next, List<WheelRef> wheels, out string pendingTransition)
        {
            pendingTransition = null;
            for (int i = items.Count - 1; i >= 0; i--)
            {
                switch (items[i])
                {
                    case PlotDataSpec data:
                        pendingTransition = data.PlotPath; // applies to the node before it
                        break;
                    case LineSpec line:
                        next = CompileLine(line, next, ref pendingTransition);
                        break;
                    case ChoiceSpec choice:
                        next = CompileWheel(choice, next, wheels);
                        break;
                    case VariantGroupSpec group:
                        next = CompileVariants(group, next, wheels);
                        break;
                    case ReturnSpec ret:
                        next = ResolveReturn(ret, wheels);
                        break;
                    case NoteSpec note:
                        Graph.ToDo.Add($"Stage note \"{note.Text}\" (not built; add it by hand if needed).");
                        break;
                    case RequirementSpec:
                        break; // handled by the wheel option
                }
            }
            return next;
        }

        private Next ResolveReturn(ReturnSpec ret, List<WheelRef> wheels)
        {
            if (wheels.Count == 0)
            {
                Graph.Warnings.Add("A 'Return' outside any wheel was ignored.");
                return NextEnd.Instance;
            }
            WheelRef target = ret.Target == WikiImport.ReturnTarget.OverarchingChoice && wheels.Count > 1
                ? wheels[^2]
                : wheels[^1];
            // The line before the return gets the wheel's replies itself, like vanilla investigate branches;
            // only a return right after Shepard's line needs the wheel's blank hub entry
            return new NextWheel { Wheel = target };
        }

        private Next CompileLine(LineSpec line, Next next, ref string pendingTransition)
        {
            if (line.IsMissing)
            {
                Graph.ToDo.Add($"{line.Speaker}'s line is missing on the wiki; skipped.");
                return next;
            }

            List<TlkLine> pieces = Tlk.Match(Graph.Bank, line.Speaker, line.TextMale ?? line.Text, UsedInVariantSet, out bool ambiguous);
            if (pieces is { Count: 0 })
                pieces = null; // nothing to match, e.g. a line that is only "..."
            if (pieces != null)
            {
                if (ambiguous)
                    Graph.ToDo.Add($"Check the audio for {line.Speaker}: \"{line.Text}\" -> {string.Join("+", pieces.Select(p => p.StrRef))} (several strings have this exact text; picked in order).");
                if (UsedInVariantSet != null)
                    foreach (TlkLine piece in pieces)
                        UsedInVariantSet.Add(piece.StrRef);
            }
            if (pieces == null)
            {
                Graph.Warnings.Add($"No TLK string matches {line.Speaker}: \"{line.Text}\" (created with string ID 0).");
                pieces = new List<TlkLine> { new() { StrRef = 0, Speaker = line.Speaker, Text = line.Text } };
            }

            // A gendered line ("[his/her]") keeps the wiki's female wording for the female TLK
            string femaleText = pieces.Count == 1 && line.TextFemale != null && line.TextFemale != line.TextMale ? line.TextFemale : null;

            // Back to front: the last piece leads to 'next'
            for (int p = pieces.Count - 1; p >= 0; p--)
            {
                TlkLine piece = pieces[p];
                string transition = p == pieces.Count - 1 ? pendingTransition : null;
                if (line.IsPlayer)
                {
                    GraphReply reply = Graph.NewReply(piece.StrRef, piece.Text, autoContinue: true);
                    reply.TextFemale = femaleText;
                    reply.TransitionPath = transition;
                    LinkFromReply(reply, next);
                    next = new NextReplies { Links = new List<GraphLink> { new() { ReplyIndex = reply.Index } } };
                }
                else
                {
                    GraphEntry entry = Graph.NewEntry(line.Speaker, piece.StrRef, piece.Text);
                    entry.TextFemale = femaleText;
                    entry.TransitionPath = transition;
                    LinkFromEntry(entry, next);
                    next = new NextEntries { Entries = new List<int> { entry.Index } };
                }
            }
            pendingTransition = null;
            return next;
        }

        private Next CompileWheel(ChoiceSpec choice, Next next, List<WheelRef> wheels)
        {
            var wheel = new WheelRef();
            var inner = new List<WheelRef>(wheels) { wheel };
            // Investigate options sit on this same wheel, so both kinds of return come back here
            var investigateInner = new List<WheelRef>(wheels) { wheel, wheel };

            var options = new List<(ChoiceOptionSpec Option, WheelSlot Slot, List<WheelRef> Context)>();
            foreach (ChoiceOptionSpec option in choice.Options)
                AddWheelOption(option, option.Slot, inner, investigateInner, options);

            foreach ((ChoiceOptionSpec option, WheelSlot slot, List<WheelRef> context) in options)
            {
                // The option's reply: Shepard's first line if the option starts with one, otherwise a silent choice
                int firstLine = option.Body.FindIndex(item => item is not RequirementSpec);
                LineSpec playerLine = firstLine >= 0 && option.Body[firstLine] is LineSpec { IsPlayer: true, IsMissing: false } l ? l : null;
                List<SpecItem> rest = playerLine == null ? option.Body : option.Body.Skip(firstLine + 1).ToList();

                Next after = CompileSequence(rest, next, context, out string transition);

                GraphReply reply;
                if (playerLine != null)
                {
                    // Compile the line itself; its first piece becomes the wheel reply
                    string pending = transition;
                    Next lineNext = CompileLine(playerLine, after, ref pending);
                    if (lineNext is NextReplies { Links.Count: > 0 } replies)
                    {
                        reply = Graph.Replies[replies.Links[0].ReplyIndex];
                        reply.AutoContinue = false;
                    }
                    else
                    {
                        // The line made no reply of its own: a silent choice in its place
                        reply = Graph.NewReply(0, null, autoContinue: false);
                        reply.TransitionPath = pending;
                        LinkFromReply(reply, lineNext);
                    }
                }
                else
                {
                    reply = Graph.NewReply(0, null, autoContinue: false);
                    reply.TransitionPath = transition;
                    LinkFromReply(reply, after);
                }

                reply.Requirement = option.Requirement;
                wheel.Links.Add(new GraphLink
                {
                    ReplyIndex = reply.Index,
                    Paraphrase = option.Paraphrase,
                    Slot = slot,
                    Requirement = option.Requirement
                });
            }
            return new NextWheel { Wheel = wheel };
        }

        /// <summary>
        /// Adds a wheel option, except that an "Investigate" option that only opens another wheel isn't a reply of its own:
        /// the game has its own Investigate button, so that wheel's options go straight onto this wheel as investigate
        /// replies, and its "Return" option (the game's back button does that) is left out.
        /// </summary>
        private static void AddWheelOption(ChoiceOptionSpec option, WheelSlot slot, List<WheelRef> context, List<WheelRef> investigateContext,
            List<(ChoiceOptionSpec, WheelSlot, List<WheelRef>)> options)
        {
            if (IsInvestigateMenu(option, out ChoiceSpec subWheel))
            {
                foreach (ChoiceOptionSpec sub in subWheel.Options)
                {
                    if (sub.IsReturnOnly)
                        continue;
                    AddWheelOption(sub, WheelSlot.Investigate, investigateContext, investigateContext, options);
                }
                return;
            }
            options.Add((option, slot, context));
        }

        private static bool IsInvestigateMenu(ChoiceOptionSpec option, out ChoiceSpec subWheel)
        {
            subWheel = null;
            bool investigate = option.Slot == WheelSlot.Investigate
                || string.Equals(option.Paraphrase?.Trim(), "Investigate", StringComparison.OrdinalIgnoreCase);
            if (!investigate)
                return false;
            var body = option.Body.Where(i => i is not NoteSpec and not RequirementSpec).ToList();
            if (body.Count != 1 || body[0] is not ChoiceSpec choice)
                return false;
            subWheel = choice;
            return true;
        }

        private Next CompileVariants(VariantGroupSpec group, Next next, List<WheelRef> wheels)
        {
            Next merged = TryCompileSquadVariants(group, next, wheels);
            if (merged != null)
                return merged;

            var alternatives = new List<int>();
            HashSet<int> outerSet = UsedInVariantSet;
            UsedInVariantSet = new HashSet<int>();
            foreach (VariantSpec variant in group.Variants)
            {
                Next first = CompileSequence(variant.Body, next, wheels, out string transition);
                if (transition != null)
                    Graph.Warnings.Add($"Plot change '{transition}' at the start of '{variant.Label}' has nothing to attach to.");
                if (first is NextEnd)
                    continue;

                GraphEntry entry = AsSingleEntry(first);
                string condition = group.Kind == VariantKind.Squadmate
                    ? $"Squadmate: {variant.Label}"
                    : $"{group.Subject}: {variant.Label}";
                entry.Condition = entry.Condition == null ? condition : $"{condition} AND {entry.Condition}";
                alternatives.Add(entry.Index);
                if (group.Kind != VariantKind.Squadmate) // squad lines get conditional 415 in the writer
                    Graph.ToDo.Add($"E{entry.Index}: set the conditional for \"{condition}\".");
            }
            UsedInVariantSet = outerSet;
            return alternatives.Count == 0 ? next : new NextEntries { Entries = alternatives };
        }

        /// <summary>
        /// Squad-dependent tabs made of plain lines ("Squadmate: Kaidan", or "Kaidan: Present" / "Not present"):
        /// the lines every tab shares are built once, and only the parts that differ branch. Each squadmate's part
        /// is an entry the game skips when that squadmate isn't in the squad (conditional 415); after them comes the
        /// fallback: the "not present" tab's part, or straight on if it has none.
        /// Returns null if the tabs aren't like that (they're then built one after another as alternatives).
        /// </summary>
        private Next TryCompileSquadVariants(VariantGroupSpec group, Next next, List<WheelRef> wheels)
        {
            if (group.Variants.Count < 2)
                return null;

            // Who each tab depends on; null for the tab used when the squadmate isn't there
            var squadmateOf = new List<string>();
            foreach (VariantSpec v in group.Variants)
            {
                if (group.Kind == VariantKind.Squadmate)
                {
                    if (!LE1ConversationWriter.SquadmateTags.ContainsKey(v.Label ?? ""))
                        return null;
                    squadmateOf.Add(v.Label);
                }
                else if (group.Subject != null && LE1ConversationWriter.SquadmateTags.ContainsKey(group.Subject))
                {
                    bool absent = Regex.IsMatch(v.Label ?? "", @"(?i)\b(not|no|absent|without|none)\b");
                    squadmateOf.Add(absent ? null : group.Subject);
                }
                else
                {
                    return null;
                }
            }
            if (squadmateOf.Count(s => s == null) > 1)
                return null;

            // Each tab as lines, each with the plot data / notes that follow it
            var tokenLists = new List<List<VariantToken>>();
            foreach (VariantSpec v in group.Variants)
            {
                var tokens = new List<VariantToken>();
                var leading = new List<SpecItem>();
                foreach (SpecItem item in v.Body)
                {
                    switch (item)
                    {
                        case LineSpec line:
                            tokens.Add(new VariantToken(line));
                            break;
                        case PlotDataSpec or NoteSpec:
                            if (tokens.Count == 0)
                                leading.Add(item);
                            else
                                tokens[^1].After.Add(item);
                            break;
                        default:
                            return null; // wheels, returns, nested tabs: keep the separate versions
                    }
                }
                if (leading.Count > 0)
                    return null;
                tokenLists.Add(tokens);
            }

            // Lines every tab has, in order
            List<string> common = tokenLists[0].Select(t => t.Key).ToList();
            for (int i = 1; i < tokenLists.Count; i++)
                common = LongestCommonSubsequence(common, tokenLists[i].Select(t => t.Key).ToList());

            // Where those lines are in each tab
            var anchorPositions = new List<int[]>();
            foreach (List<VariantToken> tokens in tokenLists)
            {
                var positions = new int[common.Count];
                int c = 0;
                for (int t = 0; t < tokens.Count && c < common.Count; t++)
                    if (tokens[t].Key == common[c])
                        positions[c++] = t;
                anchorPositions.Add(positions);
            }

            // Back to front: gap after the last shared line, shared line, gap, ...
            for (int gap = common.Count; gap >= 0; gap--)
            {
                next = CompileSquadGap(group, gap, tokenLists, anchorPositions, squadmateOf, next, wheels);
                if (gap > 0)
                {
                    VariantToken anchor = tokenLists[0][anchorPositions[0][gap - 1]];
                    next = CompileSequence(anchor.Items.ToList(), next, wheels, out string transition);
                    if (transition != null)
                        Graph.Warnings.Add($"Plot change '{transition}' in '{group.Subject}' tabs has nothing to attach to.");
                }
            }
            return next;
        }

        /// <summary>The part of each tab between two shared lines, as skippable alternatives.</summary>
        private Next CompileSquadGap(VariantGroupSpec group, int gap, List<List<VariantToken>> tokenLists, List<int[]> anchorPositions,
            List<string> squadmateOf, Next next, List<WheelRef> wheels)
        {
            var alternatives = new List<int>();
            Next fallback = next;
            HashSet<int> outerSet = UsedInVariantSet;
            UsedInVariantSet = new HashSet<int>();

            for (int v = 0; v < tokenLists.Count; v++)
            {
                int start = gap == 0 ? 0 : anchorPositions[v][gap - 1] + 1;
                int end = gap == anchorPositions[v].Length ? tokenLists[v].Count : anchorPositions[v][gap];
                if (end <= start)
                    continue;

                List<SpecItem> items = tokenLists[v].Skip(start).Take(end - start).SelectMany(t => t.Items).ToList();
                Next first = CompileSequence(items, next, wheels, out string transition);
                if (transition != null)
                    Graph.Warnings.Add($"Plot change '{transition}' at the start of '{group.Variants[v].Label}' has nothing to attach to.");
                if (first is NextEnd)
                    continue;

                string squadmate = squadmateOf[v];
                if (squadmate == null)
                {
                    fallback = first; // the lines played when the squadmate isn't there
                    continue;
                }

                GraphEntry entry = AsSingleEntry(first);
                string condition = $"Squadmate: {squadmate}";
                entry.Condition = entry.Condition == null ? condition : $"{condition} AND {entry.Condition}";
                alternatives.Add(entry.Index);
                if (!string.Equals(entry.Speaker, squadmate, StringComparison.OrdinalIgnoreCase))
                    Graph.ToDo.Add($"E{entry.Index}: only plays with {squadmate} in the squad, but {(entry.Speaker == null ? "it's a blank entry before Shepard's line" : entry.Speaker + " says it")}; conditional 415 needs {squadmate}'s line, so set its conditional by hand.");
            }
            UsedInVariantSet = outerSet;

            if (alternatives.Count == 0)
                return fallback;

            // Last in the list: what plays when none of them is in the squad
            switch (fallback)
            {
                case NextEntries entries:
                    alternatives.AddRange(entries.Entries);
                    break;
                case NextEnd:
                    break;
                default:
                    alternatives.Add(AsSingleEntry(fallback).Index); // blank entry leading to Shepard's line or a wheel
                    break;
            }
            return new NextEntries { Entries = alternatives };
        }

        /// <summary>One line of a tab, with the plot data and notes that follow it.</summary>
        private sealed class VariantToken
        {
            public VariantToken(LineSpec line) => Line = line;
            public LineSpec Line { get; }
            public List<SpecItem> After { get; } = new();
            public IEnumerable<SpecItem> Items => new SpecItem[] { Line }.Concat(After);
            public string Key => $"{Line.Speaker}|{Line.Text}|{string.Join(";", After.OfType<PlotDataSpec>().Select(d => d.PlotPath))}";
        }

        private static List<string> LongestCommonSubsequence(List<string> a, List<string> b)
        {
            var dp = new int[a.Count + 1, b.Count + 1];
            for (int i = a.Count - 1; i >= 0; i--)
                for (int j = b.Count - 1; j >= 0; j--)
                    dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            var result = new List<string>();
            for (int i = 0, j = 0; i < a.Count && j < b.Count;)
            {
                if (a[i] == b[j]) { result.Add(a[i]); i++; j++; }
                else if (dp[i + 1, j] >= dp[i, j + 1]) i++;
                else j++;
            }
            return result;
        }

        /// <summary>The single entry a point starts at, adding a blank entry if it is a wheel, replies or a set of alternatives.</summary>
        private GraphEntry AsSingleEntry(Next next)
        {
            switch (next)
            {
                case NextEntries { Entries.Count: 1 } single:
                    return Graph.Entries[single.Entries[0]];
                case NextEnd:
                    return null;
                default:
                    GraphEntry blank = Graph.NewEntry(null, 0, null);
                    LinkFromEntry(blank, next);
                    return blank;
            }
        }

        private void LinkFromEntry(GraphEntry entry, Next next)
        {
            switch (next)
            {
                case NextReplies replies:
                    entry.Links.AddRange(replies.Links);
                    break;
                case NextWheel wheel:
                    entry.Links = wheel.Wheel.Links;
                    break;
                case NextEntries entries:
                    GraphReply auto = Graph.NewReply(0, null, autoContinue: true);
                    auto.EntryIndices.AddRange(entries.Entries);
                    entry.Links.Add(new GraphLink { ReplyIndex = auto.Index });
                    break;
            }
        }

        private void LinkFromReply(GraphReply reply, Next next)
        {
            switch (next)
            {
                case NextEntries entries:
                    reply.EntryIndices.AddRange(entries.Entries);
                    break;
                case NextWheel wheel:
                    reply.EntryIndices.Add(HubOf(wheel.Wheel).Index);
                    break;
                case NextReplies replies:
                    GraphEntry blank = Graph.NewEntry(null, 0, null);
                    blank.Links.AddRange(replies.Links);
                    reply.EntryIndices.Add(blank.Index);
                    break;
            }
        }
    }
}
