using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LegendaryExplorerCore.Kismet;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.PlotDatabase;
using LegendaryExplorerCore.Sound.ISACT;
using LegendaryExplorerCore.TLK;
using LegendaryExplorerCore.TLK.ME1;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorerCore.Dialogue.WikiImport
{
    /// <summary>
    /// Builds LE1 conversations from Mass Effect Wiki cut-content markup into a new package:
    /// BioConversation nodes using the original TLK string IDs, speakers, FaceFX anim sets, and the audio
    /// (SoundCue -> SoundNodeWave -> BioSoundNodeWaveStreamingData made from the bank's .icb/.isb).
    /// </summary>
    public static class WikiConversationBuilder
    {
        /// <summary>Where new paraphrase string IDs start unless told otherwise; well above the game's own IDs.</summary>
        public const int DefaultFirstParaphraseStrRef = 9_000_000;

        /// <summary>Where conversation m_nResRefIDs start unless told otherwise.</summary>
        public const int DefaultFirstResRefID = 9000;

        /// <summary>
        /// A conversation that failed halfway would leave a BioConversation with missing properties, which stops the
        /// Dialogue Editor from opening the whole file: trash its &lt;conv&gt;_D and &lt;conv&gt;_N packages and everything in them.
        /// </summary>
        private static void RemovePartialConversation(IMEPackage pcc, string conversationName, StringBuilder report)
        {
            try
            {
                var roots = pcc.Exports.Where(e => e.Parent == null && e.ClassName == "Package"
                        && (e.ObjectName.Name == conversationName + "_D" || e.ObjectName.Name == conversationName + "_N"))
                    .ToList();
                foreach (ExportEntry root in roots)
                    EntryPruner.TrashEntryAndDescendants(root);
                if (roots.Count > 0)
                    report.AppendLine($"Removed the half-built {conversationName}_D / _N so the rest of the file still opens.");
            }
            catch (Exception e)
            {
                report.AppendLine($"Couldn't remove the half-built {conversationName}: {e.Message}. Delete {conversationName}_D and {conversationName}_N by hand before opening the file in the Dialogue Editor.");
            }
        }

        /// <summary>
        /// Runs the whole import and saves a new package at <paramref name="outputPath"/>.
        /// </summary>
        /// <param name="wikiMarkup">Wiki markup of one or more conversation sections.</param>
        /// <param name="tlkTable">Bank / string ID / speaker / text table for the banks used.</param>
        /// <param name="audioFolder">Folder with &lt;bank&gt;.icb and &lt;bank&gt;.isb files. Null to skip audio.</param>
        /// <param name="outputPath">The .pcc to create. Overwritten if it exists.</param>
        /// <returns>A report of what was built and what is left to do by hand.</returns>
        /// <param name="firstParaphraseStrRef">First string ID to give the wheel paraphrases, which have no original IDs.</param>
        /// <param name="firstResRefID">m_nResRefID for the first conversation; each next one gets the next number.</param>
        /// <param name="buildKismet">Also build Node_Data_Sequence's ConvNode/Interp objects for every line.</param>
        /// <param name="progress">Optional: told what is being built as it goes (called from the building thread).</param>
        public static string Build(string wikiMarkup, TlkLineTable tlkTable, string audioFolder, string outputPath,
            int firstParaphraseStrRef = DefaultFirstParaphraseStrRef, int firstResRefID = DefaultFirstResRefID, bool buildKismet = true,
            Action<string> progress = null)
        {
            progress?.Invoke("Reading the wiki markup...");
            var specs = WikiConversationParser.ParsePage(wikiMarkup);
            var plans = WikiConversationGrouper.Group(specs);
            // Wheels with the same options whose branches differ are merged, gated on a plot bool, when a mod can take the bool
            LE1PlotStateAllocator plotAllocator = null;
            string noPlotWhy = null;
            try
            {
                plotAllocator = LE1PlotStateAllocator.Find(outputPath, out noPlotWhy);
            }
            catch (Exception e)
            {
                noPlotWhy = e.Message;
            }
            var compiler = new ConversationGraphCompiler(tlkTable) { MergeContextWheels = plotAllocator != null };
            var graphs = plans.Select(compiler.Compile).ToList();

            var report = new StringBuilder();
            report.AppendLine(plotAllocator != null
                ? $"Plot mod for encounter bools: {Path.GetFileName(plotAllocator.ModFolder)}"
                : $"Lines that differ between encounters are kept separate (no plot mod for encounter bools): {noPlotWhy}");
            report.AppendLine($"{specs.Count} wiki section(s) -> {graphs.Count} conversation(s); TLK table has {tlkTable.Count} string(s); output {outputPath}");
            if (graphs.Count == 0)
                report.AppendLine("ERROR: no conversations found in the wiki markup (each needs its '== name ==' heading).");
            foreach (string warning in plans.SelectMany(p => p.Warnings))
                report.AppendLine($"Wiki warning: {warning}");
            report.AppendLine();

            string reportPath = Path.ChangeExtension(outputPath, ".report.txt");
            void SaveReport()
            {
                try { File.WriteAllText(reportPath, report.ToString()); } catch (Exception) { /* also returned */ }
            }

            try
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
                using IMEPackage pcc = MEPackageHandler.CreateAndOpenPackage(outputPath, MEGame.LE1, forceLoadFromDisk: true);
                var paraphraseIds = new StrRefAllocator(firstParaphraseStrRef);
                var kismetCache = new PackageCache();
                int resRefID = firstResRefID;
                int built = 0;
                for (int g = 0; g < graphs.Count; g++)
                {
                    ConversationGraph graph = graphs[g];
                    string prefix = $"Conversation {g + 1} of {graphs.Count} ({graph.Name})";
                    progress?.Invoke(prefix);
                    report.AppendLine($"[{DateTime.Now:HH:mm:ss}] building {graph.Name}...");
                    SaveReport(); // so a hang or crash still shows how far it got
                    // One conversation failing shouldn't lose the others
                    try
                    {
                        var contextPlots = new List<LE1PlotStateAllocator.ContextPlot>();
                        if (graph.Contexts.Count > 0)
                        {
                            contextPlots = plotAllocator!.ForEncounters(graph.Name, graph.Contexts.Count);
                            for (int c = 0; c < graph.Contexts.Count; c++)
                                report.AppendLine($"{graph.Name} {graph.Contexts[c]}: plot bool {contextPlots[c].Bool}, selected by transition {contextPlots[c].SetTrue} on its opening line");
                        }
                        LE1ConversationWriter.Write(pcc, graph, audioFolder, paraphraseIds, resRefID++, report, buildKismet, kismetCache, SaveReport,
                            progress == null ? null : what => progress($"{prefix}: {what}"), contextPlots);
                        built++;
                    }
                    catch (Exception e)
                    {
                        report.AppendLine($"ERROR building {graph.Name}: {e}");
                        RemovePartialConversation(pcc, graph.Name, report);
                    }
                    report.AppendLine();
                }
                report.AppendLine($"{built} of {graphs.Count} conversation(s) built; {pcc.Exports.Count} export(s) in the package.");
                if (paraphraseIds.Count > 0)
                    report.AppendLine($"New paraphrase string IDs: {firstParaphraseStrRef}-{paraphraseIds.Next - 1}");
                if (plotAllocator != null)
                {
                    try
                    {
                        report.AppendLine(plotAllocator.Save());
                    }
                    catch (Exception e)
                    {
                        report.AppendLine($"ERROR: the encounter bools' transitions couldn't be added to the mod's plot manager, so lines shared between encounters won't play right until they are: {e.Message}");
                    }
                }
                report.AppendLine($"[{DateTime.Now:HH:mm:ss}] saving...");
                progress?.Invoke($"Saving {Path.GetFileName(outputPath)}...");
                SaveReport();
                // Uncompressed: the game loads it either way, and it can be read byte for byte when something looks wrong
                pcc.Save(compress: false);
                report.AppendLine($"[{DateTime.Now:HH:mm:ss}] saved.");
            }
            catch (Exception e)
            {
                report.AppendLine($"ERROR: {e}");
            }
            SaveReport();
            return report.ToString();
        }
    }

    /// <summary>Hands out new string IDs, one per distinct text.</summary>
    public class StrRefAllocator
    {
        private readonly Dictionary<string, int> ByText = new();
        public int Next { get; private set; }
        public int Count => ByText.Count;

        public StrRefAllocator(int first)
        {
            Next = first;
        }

        public int For(string text)
        {
            if (!ByText.TryGetValue(text, out int id))
            {
                id = Next++;
                ByText[text] = id;
            }
            return id;
        }
    }

    /// <summary>
    /// Writes one <see cref="ConversationGraph"/> into an LE1 package.
    /// </summary>
    public static class LE1ConversationWriter
    {
        /// <summary>LE1 squadmate speaker tags, by the names the wiki uses.</summary>
        /// <summary>Node and FaceFX length for a line whose sound length isn't known.</summary>
        public const float DefaultLineLength = 3f;

        /// <summary>
        /// How long a line without a sound stays up: about reading speed (15 characters a second), 2 to 15 seconds.
        /// </summary>
        public static float SilentLineLength(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return DefaultLineLength;
            return Math.Clamp(text.Trim().Length / 15f + 0.5f, 2f, 15f);
        }

        /// <summary>The flat FaceFX curve that sets each line's length until real lip sync is added.</summary>
        public const string LengthCurveName = "Open";

        /// <summary>Conditional every henchman line uses.</summary>
        public const int HenchmanConditional = 415;

        public static readonly Dictionary<string, string> SquadmateTags = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Kaidan"] = "hench_humanmale",
            ["Ashley"] = "hench_humanfemale",
            ["Liara"] = "hench_asari",
            ["Garrus"] = "hench_turian",
            ["Wrex"] = "hench_krogan",
            ["Tali"] = "hench_quarian",
        };

        /// <summary>Order squadmates take in the speaker list, as in the game's own conversations.</summary>
        private static readonly string[] SquadmateOrder = { "Kaidan", "Ashley", "Liara", "Garrus", "Wrex", "Tali" };

        /// <summary>LE1 localized TLK suffixes (tlk_DE, tlk_M_DE, ...). Each gets the English text until it's translated.</summary>
        public static readonly string[] TlkLanguages = { "CS", "DE", "ES", "FR", "HU", "IT", "JA", "PL", "PLPC", "RA", "RU" };

        private const string PlayerSpeaker = GraphReply.PlayerSpeaker;

        public static void Write(IMEPackage pcc, ConversationGraph graph, string audioFolder, StrRefAllocator paraphraseIds, int resRefID, StringBuilder report,
            bool buildKismet = true, PackageCache kismetCache = null, Action saveProgress = null, Action<string> progress = null,
            IReadOnlyList<LE1PlotStateAllocator.ContextPlot> contextPlots = null)
        {
            // Context bools: a gate checks the bool (bFireConditional false: nConditionalFunc is a plot bool, param 1 true / 0 false),
            // and a line leading into a merged wheel runs the transition that sets it
            void ApplyContext(PropertyCollection p, ContextBoolUse gate, ContextBoolUse sets)
            {
                if (gate != null)
                {
                    var plot = contextPlots?.ElementAtOrDefault(gate.Context) ?? throw new InvalidOperationException($"context bool {gate.Context} has no plot bool");
                    p.AddOrReplaceProp(new BoolProperty(false, "bFireConditional"));
                    p.AddOrReplaceProp(new IntProperty(plot.Bool, "nConditionalFunc"));
                    p.AddOrReplaceProp(new IntProperty(gate.Value ? 1 : 0, "nConditionalParam"));
                }
                if (sets != null)
                {
                    var plot = contextPlots?.ElementAtOrDefault(sets.Context) ?? throw new InvalidOperationException($"context bool {sets.Context} has no plot bool");
                    int transition = sets.Value ? plot.SetTrue : plot.SetFalse;
                    if (transition < 0) throw new InvalidOperationException($"context bool {sets.Context} has no transition setting it {sets.Value}");
                    p.AddOrReplaceProp(new IntProperty(transition, "nStateTransition"));
                }
            }
            void Step(string what)
            {
                report.AppendLine($"  [{DateTime.Now:HH:mm:ss}] {what}");
                saveProgress?.Invoke();
                progress?.Invoke(what);
            }
            report.AppendLine($"=== {graph.Name} ===");
            // Same layout as the game: <conv>_D holds the conversation and its TLKs, <conv>_N the FaceFX and audio
            ExportEntry dialoguePackage = pcc.CreatePackageExport(graph.Name + "_D");
            ExportEntry nodePackage = pcc.CreatePackageExport(graph.Name + "_N");

            // --- Speakers: owner (-1) is the NPC with the most lines; other NPCs get indices 0..n
            var npcLineCounts = graph.Entries.Where(e => e.Speaker != null)
                .GroupBy(e => e.Speaker, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            // Squadmates are never the owner: a squad-only conversation has no owner lines
            string owner = npcLineCounts.Keys
                .Where(s => !SquadmateTags.ContainsKey(s))
                .OrderByDescending(s => npcLineCounts[s])
                .FirstOrDefault();
            List<string> others = npcLineCounts.Keys
                .Where(s => !s.Equals(owner, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => Array.FindIndex(SquadmateOrder, q => q.Equals(s, StringComparison.OrdinalIgnoreCase)) is var i && i >= 0 ? i : 100)
                .ThenBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
            int SpeakerIndex(string speaker)
            {
                if (speaker == null || speaker.Equals(owner, StringComparison.OrdinalIgnoreCase))
                    return -1;
                if (speaker.Equals(PlayerSpeaker, StringComparison.OrdinalIgnoreCase))
                    return -2;
                return others.FindIndex(s => s.Equals(speaker, StringComparison.OrdinalIgnoreCase));
            }

            report.AppendLine($"Owner (speaker -1): {owner ?? "(none)"} -> tag '{TagFor(owner, graph.Name)}' (set by whoever starts the conversation)");
            for (int i = 0; i < others.Count; i++)
                report.AppendLine($"Speaker {i}: {others[i]} -> tag '{TagFor(others[i], graph.Name)}'");

            // --- Audio
            Step("audio");
            Dictionary<string, ExportEntry> cuesByName = WriteAudio(pcc, nodePackage, graph, audioFolder, report, out Dictionary<string, float> soundLengths);
            // Seconds each string ID plays (the longer of its two versions); without a sound, a guess from the text
            float LineLength(int strRef, string text)
            {
                float f = soundLengths.TryGetValue($"VO_{strRef}", out float a) ? a : 0;
                float m = soundLengths.TryGetValue($"VO_{strRef}_M", out float b) ? b : 0;
                float longest = Math.Max(f, m);
                return longest > 0 ? longest : SilentLineLength(text);
            }

            Step("FaceFX");
            // --- FaceFX: one male and one female set per speaker, indexed speakerIndex + 2
            var spoken = graph.SpokenStrRefs();
            var allSpeakers = new List<string> { PlayerSpeaker, owner };
            allSpeakers.AddRange(others);
            var maleSets = new ArrayProperty<ObjectProperty>("m_aMaleFaceSets");
            var femaleSets = new ArrayProperty<ObjectProperty>("m_aFemaleFaceSets");
            foreach (string speaker in allSpeakers)
            {
                string setName = speaker == PlayerSpeaker ? "Player" : speaker == owner ? "Owner" : TagFor(speaker, graph.Name);
                spoken.TryGetValue(speaker ?? "", out var strRefs);
                strRefs ??= new SortedSet<int>();
                maleSets.Add(new ObjectProperty(WriteFaceFX(pcc, nodePackage, $"FXA_{graph.Name}_{setName}_M", strRefs, cuesByName, soundLengths, true).UIndex));
                femaleSets.Add(new ObjectProperty(WriteFaceFX(pcc, nodePackage, $"FXA_{graph.Name}_{setName}_F", strRefs, cuesByName, soundLengths, false).UIndex));
            }

            Step("plot transitions");
            // --- Plot transitions
            var transitionIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in graph.Entries.Select(e => e.TransitionPath).Concat(graph.Replies.Select(r => r.TransitionPath)).Where(p => p != null).Distinct())
            {
                int id = FindTransitionId(path);
                transitionIds[path] = id;
                report.AppendLine(id >= 0
                    ? $"Plot transition {path} -> {id}"
                    : $"TODO: no plot transition found for {path}; nStateTransition left at -1.");
            }
            int TransitionFor(string path) => path != null && transitionIds.TryGetValue(path, out int id) ? id : -1;

            Step("nodes");
            // --- Nodes. Every spoken line gets an nExportID, used by its Kismet in Node_Data_Sequence
            var paraphrases = new SortedDictionary<int, string>();
            var nodeSequences = new List<(int exportID, int strRef, string text)>();
            int nextExportID = 1;
            int ExportIDFor(int strRef, string text)
            {
                if (strRef <= 0)
                    return -1;
                int id = nextExportID++;
                nodeSequences.Add((id, strRef, text));
                return id;
            }
            int henchLines = 0;
            var entryList = new ArrayProperty<StructProperty>("m_EntryList");
            foreach (GraphEntry entry in graph.Entries)
            {
                PropertyCollection p = NewNode(pcc, "BioDialogEntryNode");
                p.AddOrReplaceProp(new StringRefProperty(Math.Max(0, entry.StrRef), "srText"));
                p.AddOrReplaceProp(new IntProperty(SpeakerIndex(entry.Speaker), "nSpeakerIndex"));
                p.AddOrReplaceProp(new IntProperty(-2, "nListenerIndex")); // NPC lines are said to the player
                p.AddOrReplaceProp(new IntProperty(ExportIDFor(entry.StrRef, entry.Text), "nExportID"));
                p.AddOrReplaceProp(new IntProperty(TransitionFor(entry.TransitionPath), "nStateTransition"));
                ApplyContext(p, entry.Gate, entry.SetsContext);
                // Henchman lines only play if that henchman is in the squad
                if (entry.Speaker != null && SquadmateTags.ContainsKey(entry.Speaker))
                {
                    p.AddOrReplaceProp(new IntProperty(HenchmanConditional, "nConditionalFunc"));
                    henchLines++;
                }

                var links = new ArrayProperty<StructProperty>("ReplyListNew");
                foreach (GraphLink link in entry.Links)
                {
                    PropertyCollection lp = GlobalUnrealObjectInfo.getDefaultStructValue(MEGame.LE1, "BioDialogReplyListDetails", true, pcc)
                                            ?? new PropertyCollection();
                    lp.AddOrReplaceProp(new IntProperty(link.ReplyIndex, "nIndex"));
                    int paraphraseId = string.IsNullOrEmpty(link.Paraphrase) ? 0 : paraphraseIds.For(link.Paraphrase);
                    if (paraphraseId > 0)
                        paraphrases[paraphraseId] = link.Paraphrase;
                    lp.AddOrReplaceProp(new StringRefProperty(paraphraseId, "srParaphrase"));
                    lp.AddOrReplaceProp(new StrProperty(link.Paraphrase ?? "", "sParaphrase"));
                    SetEnum(lp, "EReplyCategory", "Category", CategoryFor(link));
                    links.Add(new StructProperty("BioDialogReplyListDetails", lp));
                }
                p.AddOrReplaceProp(links);
                entryList.Add(new StructProperty("BioDialogEntryNode", p));
            }

            var replyList = new ArrayProperty<StructProperty>("m_ReplyList");
            foreach (GraphReply reply in graph.Replies)
            {
                PropertyCollection p = NewNode(pcc, "BioDialogReplyNode");
                p.AddOrReplaceProp(new IntProperty(-1, "nListenerIndex")); // player lines are said to the owner
                p.AddOrReplaceProp(new StringRefProperty(Math.Max(0, reply.StrRef), "srText"));
                p.AddOrReplaceProp(new EnumProperty(reply.AutoContinue ? "REPLY_AUTOCONTINUE" : "REPLY_STANDARD", "EReplyTypes", MEGame.LE1, "ReplyType"));
                p.AddOrReplaceProp(new IntProperty(ExportIDFor(reply.StrRef, reply.Text), "nExportID"));
                p.AddOrReplaceProp(new IntProperty(TransitionFor(reply.TransitionPath), "nStateTransition"));
                ApplyContext(p, reply.Gate, reply.SetsContext);
                string style = reply.Requirement switch
                {
                    SkillRequirement.Charm => "GUI_STYLE_CHARM",
                    SkillRequirement.Intimidate => "GUI_STYLE_INTIMIDATE",
                    _ => "GUI_STYLE_NONE"
                };
                p.AddOrReplaceProp(new EnumProperty(style, "EConvGUIStyles", MEGame.LE1, "eGUIStyle"));
                p.AddOrReplaceProp(new ArrayProperty<IntProperty>(reply.EntryIndices.Select(i => new IntProperty(i)), "EntryList"));
                replyList.Add(new StructProperty("BioDialogReplyNode", p));
            }

            var speakerList = new ArrayProperty<StructProperty>("m_SpeakerList");
            foreach (string speaker in others)
            {
                var sp = new PropertyCollection { new NameProperty(TagFor(speaker, graph.Name), "sSpeakerTag") };
                speakerList.Add(new StructProperty("BioDialogSpeaker", sp));
            }

            var startList = new ArrayProperty<IntProperty>(graph.Starts.Select(s => new IntProperty(s.EntryIndex)), "m_StartingList");

            ExportEntry conversation = pcc.CreateExport(new NameReference(graph.Name + "_dlg"), "BioConversation", dialoguePackage, indexed: false);
            PropertyCollection convProps = conversation.GetProperties();
            convProps.AddOrReplaceProp(startList);
            convProps.AddOrReplaceProp(entryList);
            if (henchLines > 0)
                report.AppendLine($"Henchman lines: {henchLines} entr{(henchLines == 1 ? "y" : "ies")} set to conditional {HenchmanConditional}.");
            convProps.AddOrReplaceProp(replyList);
            convProps.AddOrReplaceProp(speakerList);
            convProps.AddOrReplaceProp(maleSets);
            convProps.AddOrReplaceProp(femaleSets);

            // Kismet node events live in Node_Data_Sequence (empty for now); non-speakers get their own FaceFX set
            ExportEntry nodeSequence = pcc.CreateExport(new NameReference("Node_Data_Sequence"), "Sequence", nodePackage, indexed: false);
            // An empty SequenceObjects list from the start, so the sequence is valid even when no Kismet gets built
            nodeSequence.WriteProperties(new PropertyCollection
            {
                new ArrayProperty<ObjectProperty>("SequenceObjects"),
                new StrProperty("Node_Data_Sequence", "ObjName")
            });
            ExportEntry nonSpeakerSet = WriteFaceFX(pcc, nodePackage, $"FXA_{graph.Name}_NonSpkr", Enumerable.Empty<int>(), cuesByName, soundLengths, true);

            Step("TLK");
            ExportEntry tlkFileSet = WriteTlk(pcc, dialoguePackage, graph, paraphrases, report);
            if (tlkFileSet != null)
                convProps.AddOrReplaceProp(new ObjectProperty(tlkFileSet.UIndex, "m_oTlkFileSet"));
            convProps.AddOrReplaceProp(new ObjectProperty(nodeSequence.UIndex, "m_pEvtSystemSeq"));
            convProps.AddOrReplaceProp(new ObjectProperty(nonSpeakerSet.UIndex, "m_pNonSpeakerFaceFXSet"));
            convProps.AddOrReplaceProp(new IntProperty(resRefID, "m_nResRefID"));
            conversation.WriteProperties(convProps);

            // ConvNode -> Interp -> EndCurrentConvNode for every spoken line
            if (buildKismet && nodeSequences.Count > 0)
            {
                kismetCache ??= new PackageCache();
                var sequenceObjects = new List<ExportEntry>();
                for (int i = 0; i < nodeSequences.Count; i++)
                {
                    if (i % 25 == 0)
                        Step($"Kismet {i}/{nodeSequences.Count}");
                    progress?.Invoke($"Matinee {i + 1} of {nodeSequences.Count}");
                    (int exportID, int strRef, string text) = nodeSequences[i];
                    sequenceObjects.AddRange(ConversationNodeSequence.CreateNodeObjects(pcc, exportID, resRefID, strRef, text, kismetCache, LineLength(strRef, text)));
                }
                Step("adding Kismet to Node_Data_Sequence");
                ConversationNodeSequence.AddObjectsToSequenceFast(nodeSequence, sequenceObjects);
                report.AppendLine($"Node_Data_Sequence: {nodeSequences.Count} node(s) (nExportID 1-{nodeSequences.Count}), each ConvNode -> Interp (as long as the line's sound; guessed from the text if it has none, VOElements track) -> EndCurrentConvNode.");
            }
            else
            {
                report.AppendLine($"Node_Data_Sequence: left empty (nExportIDs 1-{nodeSequences.Count} are set on the nodes).");
            }
            Step("done");

            report.AppendLine($"Conversation {conversation.InstancedFullPath}: {graph.Entries.Count} entries, {graph.Replies.Count} replies, m_nResRefID {resRefID}");
            for (int i = 0; i < graph.Starts.Count; i++)
                report.AppendLine($"  Start {i} ({graph.Starts[i].Label}) -> entry {graph.Starts[i].EntryIndex}");
            foreach (string warning in graph.Warnings)
                report.AppendLine($"WARNING: {warning}");
            foreach (string todo in graph.ToDo.Distinct())
                report.AppendLine($"TODO: {todo}");
        }

        /// <summary>
        /// The conversation's TLKs, laid out as in the game: tlk (female) and tlk_M (male) plus tlk_&lt;LANG&gt; / tlk_M_&lt;LANG&gt;
        /// for every localization (English text until translated), and a BioTlkFileSet "TlkSet_&lt;conv&gt;" pointing at them.
        /// </summary>
        private static ExportEntry WriteTlk(IMEPackage pcc, ExportEntry dialoguePackage, ConversationGraph graph, SortedDictionary<int, string> paraphrases, StringBuilder report)
        {
            var male = new SortedDictionary<int, string>();
            var female = new SortedDictionary<int, string>();
            void Add(int id, string text, string femaleText)
            {
                if (id <= 0 || string.IsNullOrEmpty(text))
                    return;
                male.TryAdd(id, text);
                female.TryAdd(id, femaleText ?? text);
            }
            foreach (GraphEntry e in graph.Entries) Add(e.StrRef, e.Text, e.TextFemale);
            foreach (GraphReply r in graph.Replies) Add(r.StrRef, r.Text, r.TextFemale);
            foreach ((int id, string text) in paraphrases) Add(id, text, null);

            if (male.Count == 0)
            {
                // A TLK needs at least one string to compress, and there's nothing to show anyway
                report.AppendLine("TLK: none made - no line matched a string, so there is no text for this conversation. Set the lines' strings by hand.");
                return null;
            }

            BioTlkFileSet tlkSet = BioTlkFileSet.Create();
            var femaleTlks = new List<ExportEntry>();
            var maleTlks = new List<ExportEntry>();

            // Default (English) first, then each language: tlk, tlk_CS, ... then tlk_M, tlk_M_CS, ...
            var suffixes = new List<string> { "" };
            suffixes.AddRange(TlkLanguages.Select(l => "_" + l));
            foreach (string suffix in suffixes)
            {
                ExportEntry tlk = pcc.CreateExport(new NameReference("tlk" + suffix), "BioTlkFile", dialoguePackage, indexed: false);
                WriteTalkFile(tlk, female);
                femaleTlks.Add(tlk);
            }
            foreach (string suffix in suffixes)
            {
                ExportEntry tlk = pcc.CreateExport(new NameReference("tlk_M" + suffix), "BioTlkFile", dialoguePackage, indexed: false);
                WriteTalkFile(tlk, male);
                maleTlks.Add(tlk);
            }
            for (int i = 0; i < suffixes.Count; i++)
            {
                string language = i == 0 ? "Int" : TlkLanguages[i - 1];
                tlkSet.TlkSets.Add(language, new BioTlkFileSet.BioTlkSet { Male = maleTlks[i].UIndex, Female = femaleTlks[i].UIndex });
            }

            ExportEntry setExport = pcc.CreateExport(new NameReference("TlkSet_" + graph.Name), "BioTlkFileSet", dialoguePackage, indexed: false);
            setExport.WritePropertiesAndBinary(new PropertyCollection(), tlkSet);

            report.AppendLine($"TLK: {male.Count} string(s) ({paraphrases.Count} new paraphrase IDs) in tlk/tlk_M and {TlkLanguages.Length} localized copies each; set {setExport.InstancedFullPath}.");
            return setExport;
        }

        private static void WriteTalkFile(ExportEntry export, SortedDictionary<int, string> strings)
        {
            var huffman = new HuffmanCompression();
            huffman.LoadInputData(strings.Select(kv => new TLKStringRef(kv.Key, kv.Value)).ToList());
            huffman.SerializeTalkfileToExport(export);
        }

        private static PropertyCollection NewNode(IMEPackage pcc, string structName)
        {
            // Same defaults the Dialogue Editor uses for a clean node
            PropertyCollection p = GlobalUnrealObjectInfo.getDefaultStructValue(MEGame.LE1, structName, true, pcc);
            p.AddOrReplaceProp(new EnumProperty("GUI_STYLE_NONE", "EConvGUIStyles", MEGame.LE1, "eGUIStyle"));
            p.AddOrReplaceProp(new IntProperty(-1, "nScriptIndex"));
            p.AddOrReplaceProp(new BoolProperty(true, "bFireConditional"));
            p.AddOrReplaceProp(new IntProperty(-1, "nConditionalFunc"));
            p.AddOrReplaceProp(new IntProperty(-1, "nConditionalParam"));
            p.AddOrReplaceProp(new IntProperty(-1, "nStateTransition"));
            p.AddOrReplaceProp(new IntProperty(-1, "nStateTransitionParam"));
            p.AddOrReplaceProp(new IntProperty(1, "nCameraIntimacy"));
            return p;
        }

        /// <summary>Sets an enum, reusing the property name the struct's defaults use for that enum type if it differs.</summary>
        private static void SetEnum(PropertyCollection p, string enumType, string fallbackName, string value)
        {
            NameReference name = p.OfType<EnumProperty>().FirstOrDefault(e => e.EnumType == enumType)?.Name ?? fallbackName;
            p.AddOrReplaceProp(new EnumProperty(value, enumType, MEGame.LE1, name));
        }

        /// <summary>Wheel position from the wiki's class code: left side Friendly/Investigate/Hostile, right side Agree/Default/Disagree.</summary>
        private static string CategoryFor(GraphLink link)
        {
            if (string.IsNullOrEmpty(link.Paraphrase))
                return "REPLY_CATEGORY_DEFAULT";
            return link.Slot switch
            {
                WheelSlot.Charm => "REPLY_CATEGORY_FRIENDLY",
                WheelSlot.Investigate => "REPLY_CATEGORY_INVESTIGATE",
                WheelSlot.Intimidate => "REPLY_CATEGORY_HOSTILE",
                WheelSlot.Paragon => "REPLY_CATEGORY_AGREE",
                WheelSlot.Renegade => "REPLY_CATEGORY_DISAGREE",
                _ => "REPLY_CATEGORY_DEFAULT"
            };
        }

        /// <summary>
        /// A speaker's tag: hench_* for squadmates; otherwise the level prefix of the conversation and the name,
        /// like the game's own (lav20_oronath for Oronath in lav20_oronath, lav40_fred for Fred in lav40_fredmazzei).
        /// </summary>
        public static string TagFor(string speaker, string conversationName = null)
        {
            if (string.IsNullOrWhiteSpace(speaker))
                return "owner";
            if (SquadmateTags.TryGetValue(speaker, out string tag))
                return tag;
            string name = string.Join("_", speaker.ToLowerInvariant().Split(new[] { ' ', '\'' }, StringSplitOptions.RemoveEmptyEntries));
            string level = LevelPrefix(conversationName);
            if (level == null || name.StartsWith(level + "_", StringComparison.OrdinalIgnoreCase))
                return name;
            return $"{level}_{name}";
        }

        /// <summary>The level part of a conversation name: "lav20" for lav20_trig15_fred_hiding, "sp" for sp_news_vids.</summary>
        public static string LevelPrefix(string conversationName)
        {
            if (string.IsNullOrWhiteSpace(conversationName))
                return null;
            int underscore = conversationName.IndexOf('_');
            return (underscore > 0 ? conversationName[..underscore] : conversationName).ToLowerInvariant();
        }

        /// <summary>
        /// Creates the bank's streaming data from its .icb/.isb, then a SoundNodeWave and SoundCue for every
        /// sound the conversation uses (VO_&lt;id&gt; for female Shepard, VO_&lt;id&gt;_M for male).
        /// </summary>
        /// <returns>Cues by name (VO_123, VO_123_M).</returns>
        private static Dictionary<string, ExportEntry> WriteAudio(IMEPackage pcc, ExportEntry container, ConversationGraph graph, string audioFolder, StringBuilder report,
            out Dictionary<string, float> lengths)
        {
            var cues = new Dictionary<string, ExportEntry>(StringComparer.OrdinalIgnoreCase);
            lengths = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(audioFolder) || !Directory.Exists(audioFolder))
            {
                report.AppendLine("Audio: none (no audio folder), so the conversation is silent; node lengths are guessed from each line's text.");
                return cues;
            }

            string bank = FindBankFile(audioFolder, graph.Bank);
            if (bank == null)
            {
                report.AppendLine($"Audio: TODO: {graph.Bank}.icb/.isb not found in {audioFolder}; no audio linked.");
                return cues;
            }
            if (!bank.Equals(graph.Bank, StringComparison.OrdinalIgnoreCase))
                report.AppendLine($"Audio: no {graph.Bank}.icb; using the closest bank name, {bank}.icb/.isb.");

            string icbPath = Path.Combine(audioFolder, bank + ".icb");
            string isbPath = Path.Combine(audioFolder, bank + ".isb");
            ExportEntry streamingData = ISACTHelper.CreateSoundNodeWaveStreamingData(pcc, bank, icbPath, isbPath);
            Dictionary<string, string> bankSounds = SoundNamesInBank(File.ReadAllBytes(icbPath));
            ISACTBankPair banks = null;
            try
            {
                using FileStream icbFs = File.OpenRead(icbPath);
                using FileStream isbFs = File.OpenRead(isbPath);
                banks = new ISACTBankPair { ICBBank = new ISACTBank(icbFs), ISBBank = new ISACTBank(isbFs, deferSampleData: true) };
            }
            catch (Exception e)
            {
                report.AppendLine($"Audio: TODO: couldn't read {bank}.icb/.isb for line lengths ({e.Message}); nodes use {DefaultLineLength} s.");
            }
            var noLength = new List<string>();

            int linked = 0;
            var missing = new List<int>();
            var oneGender = new List<string>();
            foreach (int strRef in graph.SpokenStrRefs().Values.SelectMany(s => s).Distinct().OrderBy(s => s))
            {
                int found = 0;
                foreach (string soundName in new[] { $"VO_{strRef}", $"VO_{strRef}_M" })
                {
                    // The bank's own spelling (some are VO_123_m) is what the streaming data looks up
                    if (!bankSounds.TryGetValue(soundName, out string bankName))
                        continue;
                    found++;

                    ExportEntry wave = pcc.CreateExport(new NameReference($"{bank}:{bankName}"), "SoundNodeWave", container, indexed: false);
                    var waveProps = new PropertyCollection
                    {
                        new FloatProperty(1, "Volume"),
                        new ObjectProperty(streamingData.UIndex, "BioStreamingData")
                    };
                    wave.WritePropertiesAndBinary(waveProps, SoundNodeWave.Create());

                    ExportEntry cue = pcc.CreateExport(new NameReference(soundName), "SoundCue", container, indexed: false);
                    var cueProps = new PropertyCollection
                    {
                        new NameProperty("DLG", "SoundGroup"),
                        new ObjectProperty(wave.UIndex, "FirstNode")
                    };
                    cue.WritePropertiesAndBinary(cueProps, SoundCue.Create());
                    cues[soundName] = cue;
                    linked++;
                    if (banks != null)
                    {
                        float seconds = SoundLength(banks, bankName);
                        if (seconds > 0)
                            lengths[soundName] = seconds;
                        else
                            noLength.Add(bankName);
                    }
                }
                if (found == 0)
                    missing.Add(strRef);
                else if (found == 1)
                    oneGender.Add(cues.ContainsKey($"VO_{strRef}") ? $"VO_{strRef} (no _M)" : $"VO_{strRef}_M (no female)");
            }

            report.AppendLine($"Audio: {streamingData.InstancedFullPath} from {bank}.icb/.isb; {linked} sound(s) linked.");
            if (oneGender.Count > 0)
                report.AppendLine($"Audio: only one version in the bank, used for both Shepards: {string.Join(", ", oneGender)}");
            if (noLength.Count > 0)
                report.AppendLine($"Audio: TODO: couldn't get a length for {string.Join(", ", noLength)}; those nodes use {DefaultLineLength} s.");
            if (missing.Count > 0)
                report.AppendLine($"Audio: TODO: no sound for these string IDs in {bank}.icb (lines are silent): {string.Join(", ", missing)}");
            return cues;
        }

        /// <summary>Seconds a bank sound plays: the summed lengths of the samples its event plays. 0 if unknown.</summary>
        private static float SoundLength(ISACTBankPair banks, string soundName)
        {
            try
            {
                int ms = ISACTAudio.GetEventSamples(banks, soundName).Sum(s => s.SampleInfo?.TimeLength ?? 0);
                return ms / 1000f;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>The bank with this name, or else the one whose name is closest (e.g. glb01_jared for gbl01_jered).</summary>
        private static string FindBankFile(string audioFolder, string bank)
        {
            if (File.Exists(Path.Combine(audioFolder, bank + ".icb")) && File.Exists(Path.Combine(audioFolder, bank + ".isb")))
                return bank;
            string best = null;
            int bestDistance = int.MaxValue;
            foreach (string icb in Directory.EnumerateFiles(audioFolder, "*.icb"))
            {
                string name = Path.GetFileNameWithoutExtension(icb);
                if (!File.Exists(Path.Combine(audioFolder, name + ".isb")))
                    continue;
                int d = Distance(name.ToLowerInvariant(), bank.ToLowerInvariant());
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = name;
                }
            }
            // Only typo-sized differences
            return bestDistance <= 3 ? best : null;
        }

        private static int Distance(string a, string b)
        {
            var d = new int[a.Length + 1, b.Length + 1];
            for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= b.Length; j++) d[0, j] = j;
            for (int i = 1; i <= a.Length; i++)
                for (int j = 1; j <= b.Length; j++)
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            return d[a.Length, b.Length];
        }

        /// <summary>
        /// The VO_ sound names in an ICB (stored as UTF-16), keyed case-insensitively to the bank's own spelling.
        /// </summary>
        private static Dictionary<string, string> SoundNamesInBank(byte[] icb)
        {
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int start = 0; start < 2; start++)
            {
                string text = Encoding.Unicode.GetString(icb, start, (icb.Length - start) & ~1);
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"VO_\d+(?:_[Mm])?(?![A-Za-z0-9_])"))
                    names.TryAdd(m.Value, m.Value);
            }
            return names;
        }

        /// <summary>
        /// A FaceFX anim set with one line per string ID, each pointing at its SoundCue (no lip sync yet; one flat curve sets its length).
        /// Male sets use VO_&lt;id&gt;_M where the bank has it; female sets use VO_&lt;id&gt;.
        /// </summary>
        private static ExportEntry WriteFaceFX(IMEPackage pcc, ExportEntry container, string name, IEnumerable<int> strRefs,
            Dictionary<string, ExportEntry> cues, Dictionary<string, float> lengths, bool isMale)
        {
            FaceFXAnimSet set = FaceFXAnimSet.Create(MEGame.LE1);
            int lengthCurve = -1;
            var referencedCues = new ArrayProperty<ObjectProperty>("ReferencedSoundCues");

            foreach (int strRef in strRefs)
            {
                string preferred = isMale ? $"VO_{strRef}_M" : $"VO_{strRef}";
                string fallback = isMale ? $"VO_{strRef}" : $"VO_{strRef}_M";
                if (!cues.TryGetValue(preferred, out ExportEntry cue) && !cues.TryGetValue(fallback, out cue))
                    continue;

                ExportEntry wave = pcc.GetUExport(cue.GetProperty<ObjectProperty>("FirstNode").Value);
                string lineName = $"FXA_{strRef}{(isMale ? "_M" : "")}";
                set.Names.Add(lineName);
                int lineNameIndex = set.Names.Count - 1;

                // No lip sync yet: one flat curve (weight 0) with keys at the start and end, so the line is as long as its sound
                var animationNames = new List<int>();
                var points = new List<FaceFXControlPoint>();
                var numKeys = new List<int>();
                float seconds = lengths.TryGetValue(cue.ObjectName.Name, out float l) ? l : DefaultLineLength;
                if (lengthCurve < 0)
                {
                    set.Names.Add(LengthCurveName);
                    lengthCurve = set.Names.Count - 1;
                }
                animationNames.Add(lengthCurve);
                points.Add(new FaceFXControlPoint { time = 0, weight = 0, inTangent = 0, leaveTangent = 0 });
                points.Add(new FaceFXControlPoint { time = seconds, weight = 0, inTangent = 0, leaveTangent = 0 });
                numKeys.Add(2);

                set.Lines.Add(new FaceFXLine
                {
                    NameIndex = lineNameIndex,
                    NameAsString = lineName,
                    AnimationNames = animationNames,
                    Points = points,
                    NumKeys = numKeys,
                    FadeInTime = 0.16f,
                    FadeOutTime = 0.22f,
                    Path = cue.InstancedFullPath,
                    ID = wave.ObjectName.Name,
                    Index = set.Lines.Count
                });
                referencedCues.Add(new ObjectProperty(cue.UIndex));
            }

            ExportEntry export = pcc.CreateExport(new NameReference(name), "FaceFXAnimSet", container, indexed: false);
            var props = new PropertyCollection();
            if (referencedCues.Count > 0)
                props.Add(referencedCues);
            export.WritePropertiesAndBinary(props, set);
            return export;
        }

        /// <summary>
        /// Looks a Data-box path up among the LE1 plot transitions (base game and loaded mod databases).
        /// </summary>
        public static int FindTransitionId(string path)
        {
            try
            {
                var transitions = PlotDatabases.GetBasegamePlotDatabaseForGame(MEGame.LE1).Transitions.Values.ToList();
                foreach (var mod in PlotDatabases.GetModPlotContainerForGame(MEGame.LE1).Mods)
                    transitions.AddRange(mod.Transitions.Values);

                var exact = transitions.FirstOrDefault(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase));
                if (exact != null)
                    return exact.PlotId;

                // The wiki's path root may differ from the database's: match on the last two parts
                string[] parts = path.Split('.');
                if (parts.Length >= 2)
                {
                    string tail = "." + parts[^2] + "." + parts[^1];
                    var byTail = transitions.Where(t => t.Path != null && t.Path.EndsWith(tail, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (byTail.Count == 1)
                        return byTail[0].PlotId;
                }
            }
            catch (Exception)
            {
                // Database not available: leave unset
            }
            return -1;
        }
    }
}
