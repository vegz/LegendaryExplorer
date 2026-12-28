using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace LegendaryExplorerCore.Dialogue.WikiImport
{
    /// <summary>
    /// Tells apart pasted wiki page URLs from pasted wiki markup.
    /// </summary>
    public static class WikiPageUrls
    {
        private static readonly Regex UrlRegex = new(@"https?://[^\s<>""|;]+", RegexOptions.IgnoreCase); // page titles can have ' and , in them

        /// <summary>
        /// The page URLs in the input, in order and without repeats, if the input is only URLs
        /// (one or more, separated by new lines, spaces, semicolons or |); otherwise an empty list (it is markup).
        /// </summary>
        public static List<string> Extract(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return new List<string>();

            // Markup has headings or speaker lines; URLs on their own leave only separators behind
            string leftover = UrlRegex.Replace(input, " ");
            if (Regex.IsMatch(leftover, @"[^\s,;|<>]"))
                return new List<string>();

            var urls = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in UrlRegex.Matches(input))
            {
                string url = m.Value.TrimEnd('.', ')', ']', ',');
                // Same page with different #section anchors is one page
                int hash = url.IndexOf('#');
                string page = hash >= 0 ? url[..hash] : url;
                if (seen.Add(page))
                    urls.Add(page);
            }
            return urls;
        }
    }
}
