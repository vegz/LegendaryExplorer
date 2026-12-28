using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace WikiConversationImporter
{
    /// <summary>Gets a wiki page's markup: through ?action=raw, then through the MediaWiki API if that is refused.</summary>
    public static class WikiDownloader
    {
        private static readonly HttpClient Http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            // Fandom answers 403 to requests that don't look like they come from a browser
            var client = new HttpClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36 WikiConversationImporter");
            client.DefaultRequestHeaders.Accept.ParseAdd("text/plain,application/json,*/*");
            return client;
        }

        public static async Task<string> DownloadRawMarkup(string url)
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

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("parse", out var parse) && parse.TryGetProperty("wikitext", out var wikitext))
                return wikitext.GetString();
            if (doc.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("info", out var info))
                throw new InvalidOperationException(info.GetString());
            throw new InvalidOperationException("The wiki didn't return the page's markup.");
        }
    }
}
