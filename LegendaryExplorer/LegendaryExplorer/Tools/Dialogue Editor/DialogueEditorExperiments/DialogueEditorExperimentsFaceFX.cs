using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using LegendaryExplorerCore.Dialogue;
using LegendaryExplorerCore.Packages;

namespace LegendaryExplorer.DialogueEditor.DialogueEditorExperiments
{
    /// <summary>
    /// Generates FaceFXAnimSets for a conversation's speakers. The sets are built by <see cref="LE1FaceFXSetGenerator"/>
    /// </summary>
    public static class DialogueEditorExperimentsFaceFX
    {
        private const string Title = "Generate LE1 FaceFX Set";

        /// <summary>Generates the male and female FaceFXAnimSets of the selected speaker, with all of their lines</summary>
        public static void GenerateFaceFXSetForSpeaker(DialogueEditorWindow dew)
        {
            if (!CanGenerate(dew)) return;

            SpeakerExtended speaker = dew.SelectedSpeaker;
            if (speaker == null || speaker.SpeakerID < -2)
            {
                MessageBox.Show(dew, "Select a speaker in the speaker list first.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Run(dew, conversation => [LE1FaceFXSetGenerator.Generate(conversation, speaker)]);
        }

        /// <summary>Generates the FaceFXAnimSets of every speaker in the selected conversation</summary>
        public static void GenerateFaceFXSetsForConversation(DialogueEditorWindow dew)
        {
            if (!CanGenerate(dew)) return;
            Run(dew, LE1FaceFXSetGenerator.GenerateAll);
        }

        private static bool CanGenerate(DialogueEditorWindow dew)
        {
            if (dew?.Pcc == null || dew.SelectedConv == null) return false;

            if (dew.Pcc.Game != MEGame.LE1)
            {
                MessageBox.Show(dew, "This only works for LE1 conversations.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            return true;
        }

        private static void Run(DialogueEditorWindow dew, Func<ConversationExtended, List<LE1FaceFXSetGenerator.Result>> generate)
        {
            ConversationExtended conversation = dew.SelectedConv;
            if (!conversation.IsParsed)
            {
                conversation.DetailedParse(); // The lines' lengths come from their InterpDatas
            }

            List<LE1FaceFXSetGenerator.Result> results;
            try
            {
                results = generate(conversation);
            }
            catch (Exception e)
            {
                MessageBox.Show(dew, $"Couldn't generate the FaceFX set:\n{e.Message}\n\nReload the file without saving it.", Title, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            dew.ForceRefreshCommand.Execute(null);
            MessageBox.Show(dew, Describe(results), Title, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private static string Describe(List<LE1FaceFXSetGenerator.Result> results)
        {
            var text = new StringBuilder();
            foreach (LE1FaceFXSetGenerator.Result result in results)
            {
                text.AppendLine($"{result.SpeakerName}: {result.LineCount} line(s), {result.LipSyncedCount} with lip sync");
                if (results.Count == 1)
                {
                    text.AppendLine($"  {result.MaleSet.InstancedFullPath}");
                    text.AppendLine($"  {result.FemaleSet.InstancedFullPath}");
                }
                AppendList(text, "Created SoundCues", result.CreatedSoundCues);
                AppendList(text, "Skipped, not in the sound bank", result.LinesWithoutAudio);
                AppendList(text, "Only has one gender's audio, used for both", result.SingleGenderLines);
                AppendList(text, "Removed, not this speaker's line", result.RemovedLines);
            }
            return text.ToString().TrimEnd();
        }

        private static void AppendList<T>(StringBuilder text, string label, List<T> items)
        {
            const int max = 10;
            if (items.Count == 0) return;
            text.AppendLine($"  {label}: {string.Join(", ", items.Take(max))}{(items.Count > max ? $" and {items.Count - max} more" : "")}");
        }
    }
}
