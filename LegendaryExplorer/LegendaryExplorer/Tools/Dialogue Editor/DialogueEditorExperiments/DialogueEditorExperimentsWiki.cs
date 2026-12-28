using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LegendaryExplorer.Dialogs;
using LegendaryExplorerCore.Dialogue.WikiImport;

namespace LegendaryExplorer.DialogueEditor.DialogueEditorExperiments
{
    /// <summary>
    /// Builds LE1 conversations from Mass Effect Wiki cut-content pages (also available as the standalone
    /// WikiConversationImporter app), and previews what the parser reads.
    /// </summary>
    public static class DialogueEditorExperimentsWiki
    {
        private static readonly HttpClient Http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            // Fandom answers 403 to requests that don't look like they come from a browser
            var client = new HttpClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36 LegendaryExplorer");
            client.DefaultRequestHeaders.Accept.ParseAdd("text/plain,application/json,*/*");
            return client;
        }

        public static async void PreviewWikiConversation(Window owner)
        {
            string markup = await AskForMarkup(owner, "Preview wiki conversation");
            if (markup == null)
                return;

            var specs = WikiConversationParser.ParsePage(markup);
            if (specs.Count == 0)
            {
                MessageBox.Show(owner, "No sections found. Each conversation needs its '== name ==' heading.",
                    "Preview wiki conversation", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int warnings = specs.Sum(s => s.Warnings.Count);
            var plans = WikiConversationGrouper.Group(specs);
            string summary = $"{specs.Count} section(s) -> {plans.Count} conversation(s), {specs.Sum(s => s.AllLines().Count())} lines, {warnings} warning(s).\n"
                + string.Join("\n", plans.Select(p => $"  {p.Name}: {p.Starts.Count} start node(s) from {string.Join(", ", p.Starts.Select(st => st.Source.Heading))}"));
            string outline = summary + "\n\n" + string.Join("\n\n" + new string('-', 80) + "\n\n", specs.Select(s => s.ToOutline()));
            ShowText(owner, "Wiki conversation preview", outline);
        }

        /// <summary>
        /// Builds LE1 conversations from wiki markup into a new package: conversation nodes using the original
        /// TLK string IDs, FaceFX sets and audio linked to the banks' .icb/.isb.
        /// </summary>
        public static async void BuildConversationsFromWiki(Window owner)
        {
            const string title = "Build LE1 conversations from wiki";
            string markup = await AskForMarkup(owner, title);
            if (markup == null)
                return;

            var folderDialog = new Microsoft.WindowsAPICodePack.Dialogs.CommonOpenFileDialog
            {
                Title = "Folder with the banks' .icb and .isb files (Cancel for silent conversations)",
                IsFolderPicker = true
            };
            string audioFolder = null;
            if (folderDialog.ShowDialog(owner) == Microsoft.WindowsAPICodePack.Dialogs.CommonFileDialogResult.Ok)
            {
                audioFolder = folderDialog.FileName;
            }
            else if (MessageBox.Show(owner, "No audio folder picked. Build silent conversations (no sound linked, node lengths guessed from the text)?",
                         title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            // Every LE1 line ships with LEC, so there's nothing to pick
            var loadLog = new System.Text.StringBuilder();
            TlkLineTable tlk;
            try
            {
                tlk = await Task.Run(() => TlkLineTable.LoadBuiltInLE1());
            }
            catch (Exception e)
            {
                MessageBox.Show(owner, $"Couldn't load the built-in LE1 line table:\n{e.Message}", title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            bool buildKismet = MessageBox.Show(owner,
                "Also build Node_Data_Sequence (ConvNode -> Interp -> EndCurrentConvNode for every line)?\n\nNo leaves it empty; the nodes still get their nExportIDs.",
                title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

            var saveDialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "New package for the conversations",
                Filter = "LE1 package (*.pcc)|*.pcc",
                FileName = "WikiConversations.pcc"
            };
            if (saveDialog.ShowDialog(owner) != true)
                return;

            // A small window that shows what is being built, so a long Matinee build doesn't look frozen
            var status = new TextBlock { Text = "Starting...", Margin = new Thickness(0, 8, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            var progressWindow = new Window
            {
                Title = title,
                Owner = owner,
                Width = 520,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel
                {
                    Margin = new Thickness(12),
                    Children = { new ProgressBar { IsIndeterminate = true, Height = 16 }, status }
                }
            };
            progressWindow.Show();
            IProgress<string> progress = new Progress<string>(step => status.Text = step); // updates on the UI thread

            string report;
            try
            {
                report = await Task.Run(() => WikiConversationBuilder.Build(markup, tlk, audioFolder, saveDialog.FileName,
                    buildKismet: buildKismet, progress: progress.Report));
            }
            catch (Exception e)
            {
                report = $"The build failed:\n{e}";
            }
            finally
            {
                progressWindow.Close();
            }
            ShowText(owner, title + " - report", loadLog + "\n" + report);
        }

        private static async Task<string> AskForMarkup(Window owner, string title)
        {
            string input = PromptDialog.Prompt(owner,
                "Paste one or more Mass Effect Wiki page URLs (one per line), or the wiki markup of one or more sections (from a page's edit box).",
                title, "", false, inputType: PromptDialog.InputType.Multiline);
            if (string.IsNullOrWhiteSpace(input))
                return null;

            string markup = input.Trim();
            List<string> urls = WikiPageUrls.Extract(markup);
            if (urls.Count == 0)
                return markup;

            // One or more page URLs: all their markup together
            var pages = new System.Text.StringBuilder();
            foreach (string url in urls)
            {
                try
                {
                    pages.AppendLine(await DownloadRawMarkup(url));
                    pages.AppendLine();
                }
                catch (Exception e)
                {
                    MessageBox.Show(owner, $"Couldn't download {url}:\n{e.Message}\n\nPaste the markup from that page's edit box instead.",
                        title, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return null;
                }
            }
            return pages.ToString();
        }

        /// <summary>
        /// Gets a wiki page's markup: first through ?action=raw, then through the MediaWiki API if that is refused.
        /// </summary>
        private static async Task<string> DownloadRawMarkup(string url)
        {
            int hash = url.IndexOf('#');
            if (hash >= 0)
                url = url[..hash];

            try
            {
                return await Http.GetStringAsync(url + (url.Contains('?') ? "&" : "?") + "action=raw");
            }
            catch (HttpRequestException)
            {
                // Fall through to the API
            }

            // https://host/wiki/Page_Title -> https://host/api.php?action=parse&page=Page_Title&prop=wikitext
            var uri = new Uri(url);
            const string wikiPrefix = "/wiki/";
            if (!uri.AbsolutePath.StartsWith(wikiPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("That doesn't look like a wiki page URL (expected .../wiki/Page_Name).");

            string title = Uri.UnescapeDataString(uri.AbsolutePath[wikiPrefix.Length..]);
            string apiUrl = $"{uri.Scheme}://{uri.Host}/api.php?action=parse&format=json&formatversion=2&prop=wikitext&page={Uri.EscapeDataString(title)}";
            string json = await Http.GetStringAsync(apiUrl);

            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("parse", out var parse) && parse.TryGetProperty("wikitext", out var wikitext))
                return wikitext.GetString();
            if (doc.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("info", out var info))
                throw new InvalidOperationException(info.GetString());
            throw new InvalidOperationException("The wiki didn't return the page's markup.");
        }

        private static void ShowText(Window owner, string title, string text)
        {
            var window = new Window
            {
                Title = title,
                Owner = owner,
                Width = 1000,
                Height = 750,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new TextBox
                {
                    Text = text,
                    IsReadOnly = true,
                    FontFamily = new FontFamily("Consolas"),
                    TextWrapping = TextWrapping.NoWrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
                }
            };
            window.Show();
        }
    }
}
