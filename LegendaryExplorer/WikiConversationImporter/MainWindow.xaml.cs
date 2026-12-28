using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using LegendaryExplorerCore;
using LegendaryExplorerCore.Dialogue.WikiImport;
using LegendaryExplorerCore.GameFilesystem;
using Microsoft.Win32;

namespace WikiConversationImporter
{
    public partial class MainWindow : Window
    {
        private const string Title_ = "LE1 Wiki Conversation Importer";

        public MainWindow()
        {
            InitializeComponent();
            GameFolderBox.Text = LegendaryExplorerCoreLibSettings.Instance.LEDirectory ?? "";
            StatusText.Text = string.IsNullOrEmpty(GameFolderBox.Text)
                ? "Legendary Edition not found. Set its folder if you want Node_Data_Sequence."
                : "Ready.";
        }

        private void BrowseAudio_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = "Folder with the banks' .icb and .isb files" };
            if (dialog.ShowDialog(this) == true)
                AudioFolderBox.Text = dialog.FolderName;
        }

        private void BrowseOutput_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Title = "New package for the conversations",
                Filter = "LE1 package (*.pcc)|*.pcc",
                FileName = "WikiConversations.pcc"
            };
            if (dialog.ShowDialog(this) == true)
                OutputBox.Text = dialog.FileName;
        }

        private void BrowseGame_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = "Mass Effect Legendary Edition folder (has Game\\ME1 in it)" };
            if (dialog.ShowDialog(this) == true)
                GameFolderBox.Text = dialog.FolderName;
        }

        private async void Preview_Click(object sender, RoutedEventArgs e)
        {
            SetBusy(true, "Reading the wiki page...");
            try
            {
                string markup = await GetMarkup();
                if (markup == null)
                    return;
                var specs = WikiConversationParser.ParsePage(markup);
                if (specs.Count == 0)
                {
                    Log("No sections found. Each conversation needs its '== name ==' heading.");
                    return;
                }
                var plans = WikiConversationGrouper.Group(specs);
                var sb = new StringBuilder();
                sb.AppendLine($"{specs.Count} section(s) -> {plans.Count} conversation(s), {specs.Sum(s => s.AllLines().Count())} lines, {specs.Sum(s => s.Warnings.Count)} warning(s).");
                foreach (var p in plans)
                    sb.AppendLine($"  {p.Name}: {p.Starts.Count} start node(s) from {string.Join(", ", p.Starts.Select(st => st.Source.Heading))}");
                sb.AppendLine();
                sb.Append(string.Join("\n\n" + new string('-', 80) + "\n\n", specs.Select(s => s.ToOutline())));
                Log(sb.ToString());
            }
            catch (Exception ex)
            {
                Log($"Preview failed:\n{ex}");
            }
            finally
            {
                SetBusy(false);
            }
        }

        private async void Build_Click(object sender, RoutedEventArgs e)
        {
            string audioFolder = AudioFolderBox.Text.Trim();
            string output = OutputBox.Text.Trim();
            bool buildKismet = KismetCheck.IsChecked == true;

            if (audioFolder.Length == 0)
                audioFolder = null; // silent conversations
            else if (!Directory.Exists(audioFolder)) { Warn("That audio folder doesn't exist. Leave it empty for silent conversations."); return; }
            if (string.IsNullOrEmpty(output)) { Warn("Pick where to save the new package."); return; }
            if (!int.TryParse(ResRefBox.Text, out int firstResRef) || !int.TryParse(ParaphraseBox.Text, out int firstParaphrase))
            { Warn("First m_nResRefID and first paraphrase string ID must be whole numbers."); return; }

            if (buildKismet)
            {
                string game = GameFolderBox.Text.Trim();
                if (!LEDirectory.IsValidGameDir(game))
                {
                    Warn("Node_Data_Sequence needs the Legendary Edition folder (the one with Game\\Launcher\\MassEffectLauncher.exe). Set it, or untick Build Node_Data_Sequence.");
                    return;
                }
                LegendaryExplorerCoreLibSettings.Instance.LEDirectory = game;
            }

            SetBusy(true, "Building...");
            try
            {
                string markup = await GetMarkup();
                if (markup == null)
                    return;

                TlkLineTable tlk = await Task.Run(() => TlkLineTable.LoadBuiltInLE1()); // every LE1 line ships with the app

                Log($"Building... (progress is also written to {Path.ChangeExtension(output, ".report.txt")})");
                IProgress<string> progress = new Progress<string>(step => StatusText.Text = step); // updates on this (UI) thread
                string report = await Task.Run(() => WikiConversationBuilder.Build(markup, tlk, audioFolder, output,
                    firstParaphrase, firstResRef, buildKismet, progress.Report));
                Log(report);
                StatusText.Text = $"Done: {output}";
            }
            catch (Exception ex)
            {
                Log($"The build failed:\n{ex}");
                StatusText.Text = "The build failed.";
            }
            finally
            {
                SetBusy(false, keepStatus: true);
            }
        }

        /// <summary>
        /// The pasted markup; or, if only URLs were pasted (one per line), all those pages' markup together.
        /// Null (after showing why) if there's nothing to use.
        /// </summary>
        private async Task<string> GetMarkup()
        {
            string input = MarkupBox.Text.Trim();
            if (input.Length == 0)
            {
                Warn("Paste a wiki page URL or its markup first.");
                return null;
            }

            List<string> urls = WikiPageUrls.Extract(input);
            if (urls.Count == 0)
                return input;

            var pages = new StringBuilder();
            for (int i = 0; i < urls.Count; i++)
            {
                StatusText.Text = $"Downloading page {i + 1} of {urls.Count}...";
                try
                {
                    pages.AppendLine(await WikiDownloader.DownloadRawMarkup(urls[i]));
                    pages.AppendLine();
                }
                catch (Exception ex)
                {
                    Warn($"Couldn't download {urls[i]}:\n{ex.Message}\n\nPaste the markup from that page's edit box instead.");
                    return null;
                }
            }
            StatusText.Text = $"Downloaded {urls.Count} page(s).";
            return pages.ToString();
        }

        private void SetBusy(bool busy, string status = null, bool keepStatus = false)
        {
            PreviewButton.IsEnabled = BuildButton.IsEnabled = !busy;
            BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            Cursor = busy ? System.Windows.Input.Cursors.Wait : null;
            if (status != null)
                StatusText.Text = status;
            else if (!busy && !keepStatus)
                StatusText.Text = "Ready.";
        }

        private void Log(string text)
        {
            LogBox.Text = text;
            LogBox.ScrollToHome();
        }

        private void Warn(string message) => MessageBox.Show(this, message, Title_, MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
