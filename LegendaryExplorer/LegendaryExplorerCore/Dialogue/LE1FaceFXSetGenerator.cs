using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Sound.ISACT;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorerCore.Dialogue
{
    /// <summary>
    /// Generates LE1 FaceFXAnimSets for a conversation's speakers, laid out like the game's own:
    /// <list type="bullet">
    /// <item>One line for each of the speaker's lines that has audio. Lines without it (autocontinues etc.) aren't in the set</item>
    /// <item>Each line's Index is its SoundCue's position in ReferencedSoundCues</item>
    /// <item>The first two names are the set's name and its FaceFX actor's name. The header refers to them, so even an empty set needs them</item>
    /// </list>
    /// Lines that are in the conversation's sound bank, but don't have a SoundCue yet, get one.
    /// </summary>
    public static class LE1FaceFXSetGenerator
    {
        /// <summary>Curve given to lines without lip sync. Every line in the game has it.</summary>
        private const string LengthCurveName = "jawOpen";
        private const string DefaultFaceFXActor = "SFX_HumanMale";
        private const string AnimSetClass = "FaceFXAnimSet";
        private const float DefaultLineLength = 3f;

        /// <summary>What was generated for one speaker</summary>
        public class Result
        {
            public string SpeakerName { get; init; }
            public ExportEntry MaleSet { get; internal set; }
            public ExportEntry FemaleSet { get; internal set; }
            /// <summary>Number of lines in each set</summary>
            public int LineCount { get; internal set; }
            /// <summary>Lines that kept lip sync from an existing set</summary>
            public int LipSyncedCount { get; internal set; }
            /// <summary>StringRefs that only have audio for one of the player's genders, which both sets use</summary>
            public List<int> SingleGenderLines { get; } = [];
            /// <summary>SoundCues that were created for lines that are in the sound bank</summary>
            public List<string> CreatedSoundCues { get; } = [];
            /// <summary>StringRefs of spoken lines that have no SoundCue and aren't in the sound bank, so they aren't in the sets</summary>
            public List<int> LinesWithoutAudio { get; } = [];
            /// <summary>Lines that were in the old sets, but that the speaker doesn't say in this conversation</summary>
            public List<string> RemovedLines { get; } = [];
        }

        /// <summary>A sound bank in the file</summary>
        /// <param name="Export">BioSoundNodeWaveStreamingData</param>
        /// <param name="Prefix">What the bank's SoundNodeWaves are named, before the colon</param>
        /// <param name="Sounds">The bank's own spelling of each sound's name. Some are VO_123_m</param>
        private sealed record SoundBank(ExportEntry Export, string Prefix, ISACTBankPair Banks, Dictionary<string, string> Sounds);

        /// <summary>What's read from the file before any sets are written</summary>
        private sealed record FileData(List<(ExportEntry, FaceFXAnimSet)> LipSync, List<SoundBank> SoundBanks);

        private static FileData ReadFile(IMEPackage pcc) => new(GetLipSyncSources(pcc), GetSoundBanks(pcc));

        private readonly record struct SpokenLine(int StrRef, ExportEntry Cue, string CueName, float Length);

        /// <summary>
        /// Generates the male and female FaceFXAnimSets for a speaker, and assigns them to the speaker in the conversation.
        /// The speaker's current sets are rewritten, unless something else uses them too, in which case new ones are made.
        /// </summary>
        /// <param name="conversation">Conversation the speaker is in. Must be parsed. Its export is updated</param>
        /// <param name="speaker">Speaker to generate the sets for</param>
        public static Result Generate(ConversationExtended conversation, SpeakerExtended speaker) =>
            Generate(conversation, speaker, ReadFile(conversation.Export.FileRef));

        /// <summary>
        /// Generates the sets for every speaker in the conversation. Lip sync is kept even if a line is in the wrong speaker's set.
        /// </summary>
        /// <param name="conversation">Conversation to generate the sets for. Must be parsed. Its export is updated</param>
        public static List<Result> GenerateAll(ConversationExtended conversation)
        {
            // Has to be read before any of the sets are rewritten
            FileData file = ReadFile(conversation.Export.FileRef);
            return conversation.Speakers.Where(speaker => speaker.SpeakerID >= -2).ToList()
                .ConvertAll(speaker => Generate(conversation, speaker, file));
        }

        private static Result Generate(ConversationExtended conversation, SpeakerExtended speaker, FileData file)
        {
            IMEPackage pcc = conversation.Export.FileRef;
            if (pcc.Game != MEGame.LE1)
            {
                throw new InvalidOperationException("FaceFX sets can only be generated for LE1 conversations.");
            }

            var result = new Result { SpeakerName = speaker.SpeakerName };
            var oldMale = conversation.GetFaceFX(speaker.SpeakerID, true) as ExportEntry;
            var oldFemale = conversation.GetFaceFX(speaker.SpeakerID, false) as ExportEntry;

            IEnumerable<DialogueNodeExtended> nodes = conversation.EntryList.Concat(conversation.ReplyList)
                .Where(node => node.SpeakerIndex == speaker.SpeakerID && node.LineStrRef > 0);
            IEntry container = GetContainer(conversation, oldMale ?? oldFemale);
            Dictionary<string, ExportEntry> cues = FindSoundCues(pcc, container);
            // The bank that the conversation's other lines are in comes first
            List<SoundBank> soundBanks = file.SoundBanks.OrderByDescending(bank => pcc.Exports.Count(exp => exp.Parent == container && IsWaveInBank(exp, bank.Export))).ToList();

            var maleLines = new List<SpokenLine>();
            var femaleLines = new List<SpokenLine>();
            foreach (IGrouping<int, DialogueNodeExtended> group in nodes.GroupBy(node => node.LineStrRef).OrderBy(g => g.Key))
            {
                string femaleName = $"VO_{group.Key}";
                string maleName = $"VO_{group.Key}_M";
                ExportEntry femaleCue = GetSoundCue(femaleName);
                ExportEntry maleCue = GetSoundCue(maleName);
                bool hasFemale = femaleCue is not null;
                bool hasMale = maleCue is not null;
                if (!hasFemale && !hasMale)
                {
                    if (group.Any(node => !node.IsReply || node.ReplyType == EReplyTypes.REPLY_STANDARD))
                    {
                        result.LinesWithoutAudio.Add(group.Key);
                    }
                    continue;
                }
                if (hasFemale != hasMale)
                {
                    result.SingleGenderLines.Add(group.Key);
                }

                float interpLength = group.Max(node => node.InterpData?.GetProperty<FloatProperty>("InterpLength")?.Value ?? 0);
                if (interpLength <= 0)
                {
                    interpLength = DefaultLineLength;
                }
                maleLines.Add(new SpokenLine(group.Key, maleCue ?? femaleCue, hasMale ? maleName : femaleName, GetLength(hasMale ? maleName : femaleName)));
                femaleLines.Add(new SpokenLine(group.Key, femaleCue ?? maleCue, hasFemale ? femaleName : maleName, GetLength(hasFemale ? femaleName : maleName)));

                float GetLength(string soundName) => GetSoundLength(soundBanks, soundName) is > 0 and var seconds ? seconds : interpLength;
            }

            ExportEntry GetSoundCue(string name)
            {
                if (!cues.TryGetValue(name, out ExportEntry cue) && (cue = CreateSoundCue(conversation, container, soundBanks, name)) is not null)
                {
                    cues.Add(name, cue);
                    result.CreatedSoundCues.Add(name);
                }
                return cue;
            }

            // The speaker's own sets come first
            List<FaceFXAnimSet> sources = file.LipSync.OrderBy(source => source.Item1 == oldMale || source.Item1 == oldFemale ? 0 : 1)
                .Select(source => source.Item2).ToList();
            FaceFXAnimSet maleSet = BuildSet(conversation, speaker, maleLines, sources, true, out int maleLipSynced);
            FaceFXAnimSet femaleSet = BuildSet(conversation, speaker, femaleLines, sources, false, out int femaleLipSynced);
            FindRemovedLines(oldMale, maleSet, result);
            FindRemovedLines(oldFemale, femaleSet, result);

            result.LineCount = maleLines.Count;
            result.LipSyncedCount = Math.Min(maleLipSynced, femaleLipSynced);
            result.MaleSet = WriteSet(conversation, speaker, oldMale, maleSet, maleLines, true);
            result.FemaleSet = WriteSet(conversation, speaker, oldFemale, femaleSet, femaleLines, false);

            AssignSet(conversation, speaker, result.MaleSet, "m_aMaleFaceSets");
            AssignSet(conversation, speaker, result.FemaleSet, "m_aFemaleFaceSets");
            conversation.Export.WriteProperties(conversation.BioConvo);
            speaker.FaceFX_Male = result.MaleSet;
            speaker.FaceFX_Female = result.FemaleSet;
            return result;
        }

        /// <summary>Name without the _dlg suffix, e.g. gbl01_gregor</summary>
        private static string GetConversationName(ConversationExtended conversation)
        {
            string name = conversation.Export.ObjectName.Name;
            return name.EndsWith("_dlg", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        }

        private static string GetSetName(ConversationExtended conversation, SpeakerExtended speaker) =>
            $"FXA_{GetConversationName(conversation)}_" + speaker.SpeakerID switch
            {
                -2 => "Player",
                -1 => "Owner",
                _ => speaker.SpeakerName
            };

        /// <summary>The package that holds the conversation's sets and audio, e.g. gbl01_gregor_N. Null if there isn't one</summary>
        private static IEntry GetContainer(ConversationExtended conversation, ExportEntry oldSet)
        {
            if (oldSet?.Parent is not null)
            {
                return oldSet.Parent;
            }
            return conversation.Speakers
                       .SelectMany(s => new[] { conversation.GetFaceFX(s.SpeakerID, true), conversation.GetFaceFX(s.SpeakerID, false) })
                       .OfType<ExportEntry>().FirstOrDefault(set => set.Parent is not null)?.Parent
                   ?? conversation.Export.FileRef.FindEntry(GetConversationName(conversation) + "_N");
        }

        /// <summary>The file's SoundCues by name. Where a name is used more than once, the one in the conversation's own package is picked</summary>
        private static Dictionary<string, ExportEntry> FindSoundCues(IMEPackage pcc, IEntry container)
        {
            var cues = new Dictionary<string, ExportEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (ExportEntry cue in pcc.Exports.Where(exp => exp.ClassName == "SoundCue" && !exp.IsDefaultObject)
                         .OrderBy(exp => container is not null && exp.Parent == container ? 0 : 1))
            {
                // VO_123 is usually stored as the name VO with a number, so the full name is needed
                cues.TryAdd(cue.ObjectName.Instanced, cue);
            }
            return cues;
        }

        private static bool IsWaveInBank(ExportEntry export, ExportEntry bank) =>
            export.ClassName == "SoundNodeWave" && export.GetProperty<ObjectProperty>("BioStreamingData")?.Value == bank.UIndex;

        private static List<SoundBank> GetSoundBanks(IMEPackage pcc)
        {
            var soundBanks = new List<SoundBank>();
            foreach (ExportEntry export in pcc.Exports.Where(exp => exp.ClassName == "BioSoundNodeWaveStreamingData" && !exp.IsDefaultObject))
            {
                try
                {
                    ISACTBankPair banks = export.GetBinaryData<BioSoundNodeWaveStreamingData>().BankPair;
                    var sounds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string title in banks.ICBBank.BankChunks.OfType<ContentIndexBankChunk>()
                                 .SelectMany(chunk => chunk.IndexPages).SelectMany(page => page.IndexEntries)
                                 .Where(entry => entry.ObjectType is "snde" or "sdqu" or "sdtl").Select(entry => entry.Title))
                    {
                        sounds.TryAdd(title, title);
                    }
                    string waveName = pcc.Exports.FirstOrDefault(exp => IsWaveInBank(exp, export) && exp.ObjectName.Name.Contains(':'))?.ObjectName.Name;
                    string prefix = waveName?[..waveName.IndexOf(':')] ?? export.ObjectName.Instanced;
                    soundBanks.Add(new SoundBank(export, prefix, banks, sounds));
                }
                catch (Exception)
                {
                    // Not a bank that can be read, so no sounds can be added from it
                }
            }
            return soundBanks;
        }

        /// <summary>Seconds of audio. 0 if it's not known</summary>
        private static float GetSoundLength(List<SoundBank> soundBanks, string soundName)
        {
            if (soundBanks.FirstOrDefault(bank => bank.Sounds.ContainsKey(soundName)) is not { } soundBank) return 0;
            try
            {
                return ISACTAudio.GetEventSamples(soundBank.Banks, soundName).Sum(sample => sample.SampleInfo?.TimeLength ?? 0) / 1000f;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>Creates a SoundCue, and the SoundNodeWave it plays, for a sound that's in one of the banks. Null if it isn't in any</summary>
        private static ExportEntry CreateSoundCue(ConversationExtended conversation, IEntry container, List<SoundBank> soundBanks, string soundName)
        {
            if (soundBanks.FirstOrDefault(bank => bank.Sounds.ContainsKey(soundName)) is not { } soundBank) return null;

            IMEPackage pcc = conversation.Export.FileRef;
            IEntry parent = container ?? conversation.Export.Parent;
            string waveName = $"{soundBank.Prefix}:{soundBank.Sounds[soundName]}";
            ExportEntry wave = pcc.Exports.FirstOrDefault(exp => IsWaveInBank(exp, soundBank.Export) && exp.ObjectName.Instanced.Equals(waveName, StringComparison.OrdinalIgnoreCase))
                               ?? CreateExport(pcc, parent, waveName, "SoundNodeWave", SoundNodeWave.Create(),
                               [
                                   new FloatProperty(1, "Volume"),
                                   new ObjectProperty(soundBank.Export, "BioStreamingData")
                               ]);
            return CreateExport(pcc, parent, soundName, "SoundCue", SoundCue.Create(),
            [
                new NameProperty("DLG", "SoundGroup"),
                new ObjectProperty(wave, "FirstNode")
            ]);
        }

        private static ExportEntry CreateExport(IMEPackage pcc, IEntry parent, NameReference name, string className, ObjectBinary binary, PropertyCollection props)
        {
            var export = new ExportEntry(pcc, parent, name, properties: props, binary: binary)
            {
                Class = EntryImporter.EnsureClassIsInFile(pcc, className, new RelinkerOptionsPackage())
            };
            pcc.AddExport(export);
            export.ObjectFlags |= UnrealFlags.EObjectFlags.Public | UnrealFlags.EObjectFlags.Standalone | UnrealFlags.EObjectFlags.LocalizedResource
                                  | UnrealFlags.EObjectFlags.Transactional | UnrealFlags.EObjectFlags.LoadForClient
                                  | UnrealFlags.EObjectFlags.LoadForServer | UnrealFlags.EObjectFlags.LoadForEdit;
            return export;
        }

        /// <summary>Every FaceFXAnimSet in the file, to copy existing lip sync from</summary>
        private static List<(ExportEntry, FaceFXAnimSet)> GetLipSyncSources(IMEPackage pcc)
        {
            var sets = new List<(ExportEntry, FaceFXAnimSet)>();
            foreach (ExportEntry export in pcc.Exports.Where(exp => exp.ClassName == AnimSetClass && !exp.IsDefaultObject))
            {
                if (TryReadSet(export, out FaceFXAnimSet set))
                {
                    sets.Add((export, set));
                }
            }
            return sets;
        }

        private static bool TryReadSet(ExportEntry export, out FaceFXAnimSet set)
        {
            try
            {
                set = export?.GetBinaryData<FaceFXAnimSet>();
            }
            catch (Exception)
            {
                // A broken set is one of the reasons to generate a new one
                set = null;
            }
            return set is not null;
        }

        private static FaceFXAnimSet BuildSet(ConversationExtended conversation, SpeakerExtended speaker, List<SpokenLine> lines,
            List<FaceFXAnimSet> sources, bool isMale, out int lipSynced)
        {
            lipSynced = 0;
            FaceFXAnimSet set = FaceFXAnimSet.Create(MEGame.LE1);
            set.Names.Add(GetSetName(conversation, speaker));
            set.Names.Add(GetFaceFXActorName(conversation, speaker, isMale));

            foreach (SpokenLine line in lines)
            {
                string lineName = $"FXA_{line.StrRef}{(isMale ? "_M" : "")}";
                // If the line uses the other gender's audio, it also needs that one's lip sync
                string lipSyncName = "FXA" + line.CueName[2..];
                var newLine = new FaceFXLine
                {
                    NameIndex = GetNameIndex(set, lineName),
                    NameAsString = lineName,
                    AnimationNames = [],
                    Points = [],
                    NumKeys = [],
                    FadeInTime = 0.16f,
                    FadeOutTime = 0.22f,
                    Path = line.Cue.InstancedFullPath,
                    ID = GetSoundID(conversation, line),
                    Index = set.Lines.Count
                };

                if (FindLipSync(sources, lipSyncName) is ({ } source, { } sourceLine))
                {
                    newLine.AnimationNames.AddRange(sourceLine.AnimationNames.Select(name => GetNameIndex(set, source.Names[name])));
                    newLine.Points.AddRange(sourceLine.Points);
                    newLine.NumKeys.AddRange(sourceLine.NumKeys);
                    newLine.FadeInTime = sourceLine.FadeInTime;
                    newLine.FadeOutTime = sourceLine.FadeOutTime;
                    lipSynced++;
                }
                else
                {
                    // A curve that doesn't move the face, so that the line is as long as its audio
                    newLine.AnimationNames.Add(GetNameIndex(set, LengthCurveName));
                    newLine.Points.Add(new FaceFXControlPoint { time = 0 });
                    newLine.Points.Add(new FaceFXControlPoint { time = line.Length });
                    newLine.NumKeys.Add(2);
                }
                set.Lines.Add(newLine);
            }
            return set;
        }

        private static int GetNameIndex(FaceFXAnimSet set, string name)
        {
            int index = set.Names.IndexOf(name);
            if (index < 0)
            {
                index = set.Names.Count;
                set.Names.Add(name);
            }
            return index;
        }

        /// <summary>Finds a line with animation. Flat placeholder curves don't count</summary>
        private static (FaceFXAnimSet, FaceFXLine) FindLipSync(List<FaceFXAnimSet> sources, string lineName)
        {
            foreach (FaceFXAnimSet source in sources)
            {
                FaceFXLine line = source.Lines.FirstOrDefault(l => string.Equals(l.NameAsString, lineName, StringComparison.OrdinalIgnoreCase)
                                                                   && l.Points.Any(point => point.weight != 0)
                                                                   && l.NumKeys.Count == l.AnimationNames.Count
                                                                   && l.NumKeys.Sum() == l.Points.Count
                                                                   && l.AnimationNames.All(name => name >= 0 && name < source.Names.Count));
                if (line is not null)
                {
                    return (source, line);
                }
            }
            return default;
        }

        /// <summary>The name of the SoundNodeWave the cue plays, e.g. gbl01_gregor:VO_100254_M</summary>
        private static string GetSoundID(ConversationExtended conversation, SpokenLine line)
        {
            // The wave isn't always the cue's first node, there can be e.g. an attenuation node before it
            string suffix = $":{line.CueName}";
            bool IsWave(ExportEntry exp) => exp.ClassName == "SoundNodeWave" && exp.ObjectName.Instanced.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

            IMEPackage pcc = line.Cue.FileRef;
            if (line.Cue.GetProperty<ObjectProperty>("FirstNode")?.ResolveToEntry(pcc) is ExportEntry { ClassName: "SoundNodeWave" } firstNode)
            {
                return firstNode.ObjectName.Instanced;
            }
            ExportEntry wave = pcc.Exports.Where(IsWave).OrderBy(exp => exp.Parent == line.Cue.Parent || exp.Parent == line.Cue ? 0 : 1).FirstOrDefault();
            return wave?.ObjectName.Instanced ?? GetConversationName(conversation) + suffix;
        }

        /// <summary>The FaceFX actor the set was made for. The game uses the same one for a whole conversation</summary>
        private static string GetFaceFXActorName(ConversationExtended conversation, SpeakerExtended speaker, bool isMale)
        {
            foreach (SpeakerExtended other in conversation.Speakers.OrderBy(s => s.SpeakerID == speaker.SpeakerID ? 0 : 1))
            {
                if (TryReadSet(conversation.GetFaceFX(other.SpeakerID, isMale) as ExportEntry, out FaceFXAnimSet set)
                    && set.Names.Count > 1 && set.Names[1].StartsWith("SFX_", StringComparison.OrdinalIgnoreCase))
                {
                    return set.Names[1];
                }
            }
            return DefaultFaceFXActor;
        }

        private static void FindRemovedLines(ExportEntry oldSet, FaceFXAnimSet newSet, Result result)
        {
            if (TryReadSet(oldSet, out FaceFXAnimSet old))
            {
                result.RemovedLines.AddRange(old.Lines.Select(line => line.NameAsString)
                    .Where(name => newSet.Lines.All(line => !string.Equals(line.NameAsString, name, StringComparison.OrdinalIgnoreCase))));
            }
        }

        private static ExportEntry WriteSet(ConversationExtended conversation, SpeakerExtended speaker, ExportEntry oldSet, FaceFXAnimSet set,
            List<SpokenLine> lines, bool isMale)
        {
            ExportEntry export = oldSet;
            if (export is null || export.ClassName != AnimSetClass || IsUsedElsewhere(conversation, speaker, export, isMale))
            {
                IMEPackage pcc = conversation.Export.FileRef;
                IEntry container = GetContainer(conversation, oldSet) ?? lines.FirstOrDefault().Cue?.Parent ?? conversation.Export.Parent;
                string name = $"{GetSetName(conversation, speaker)}_{(isMale ? "M" : "F")}";
                string path = container is null ? name : $"{container.InstancedFullPath}.{name}";
                NameReference reference = pcc.FindEntry(path) is null ? new NameReference(name) : pcc.GetNextIndexedName(name);
                export = CreateExport(pcc, container, reference, AnimSetClass, null, []);
            }

            PropertyCollection props = export.GetProperties();
            props.RemoveNamedProperty("ReferencedSoundCues");
            if (lines.Count > 0)
            {
                props.AddOrReplaceProp(new ArrayProperty<ObjectProperty>(lines.Select(line => new ObjectProperty(line.Cue)), "ReferencedSoundCues"));
            }
            export.WritePropertiesAndBinary(props, set);
            return export;
        }

        /// <summary>If a set is also used by another speaker or conversation, or for the speaker's other gender</summary>
        private static bool IsUsedElsewhere(ConversationExtended conversation, SpeakerExtended speaker, ExportEntry set, bool isMale)
        {
            foreach (ExportEntry export in set.FileRef.Exports.Where(exp => exp.ClassName == "BioConversation" && !exp.IsDefaultObject))
            {
                bool isThis = export == conversation.Export;
                PropertyCollection props = isThis ? conversation.BioConvo : export.GetProperties();
                foreach (string listName in new[] { "m_aMaleFaceSets", "m_aFemaleFaceSets" })
                {
                    if (props.GetProp<ArrayProperty<ObjectProperty>>(listName) is not { } list) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        bool isThisSlot = isThis && i == speaker.SpeakerID + 2 && isMale == (listName == "m_aMaleFaceSets");
                        if (list[i].Value == set.UIndex && !isThisSlot)
                        {
                            return true;
                        }
                    }
                }
                if (props.GetProp<ObjectProperty>("m_pNonSpeakerFaceFXSet")?.Value == set.UIndex)
                {
                    return true;
                }
            }
            return false;
        }

        private static void AssignSet(ConversationExtended conversation, SpeakerExtended speaker, ExportEntry set, string listName)
        {
            var list = conversation.BioConvo.GetProp<ArrayProperty<ObjectProperty>>(listName) ?? new ArrayProperty<ObjectProperty>(listName);
            // One for the player, one for the owner, then one for each speaker in the list
            int count = Math.Max(speaker.SpeakerID, conversation.Speakers.Max(s => s.SpeakerID)) + 3;
            while (list.Count < count)
            {
                list.Add(new ObjectProperty(0));
            }
            list[speaker.SpeakerID + 2] = new ObjectProperty(set);
            conversation.BioConvo.AddOrReplaceProp(list);
        }
    }
}
