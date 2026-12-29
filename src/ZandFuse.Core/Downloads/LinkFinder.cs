using System.Net;
using System.Text.RegularExpressions;

namespace ZandFuse.Core.Downloads;

/// <param name="Links">Web links in the order they appeared, each one once.</param>
/// <param name="Unsupported">Magnet, FTP and similar links that ZandFuse cannot fetch.</param>
public sealed record FoundLinks(IReadOnlyList<string> Links, int Unsupported);

/// <summary>Picks every download link out of whatever was pasted or dropped: a list, a chat message, a piece of a web page.</summary>
public static partial class LinkFinder
{
    public const int Most = 2000;

    // Ends at spaces, quotes and invisible direction marks, which Persian and Arabic text often puts around links.
    [GeneratedRegex("""(?:https?://|(?<![\w@./:-])www\.)[^\s<>"`{}|\\^\p{Cc}\u200B-\u200F\u2028-\u202E\u2066-\u2069\uFEFF«»“”‘’]+""", RegexOptions.IgnoreCase)]
    private static partial Regex InText();

    // "…a.ziphttps://b…" and "…a.zip,https://b…" are two links; "?u=https://b" and "/https://b" are one.
    [GeneratedRegex(@"(?<=[\p{L}\p{N},;'])https?://", RegexOptions.IgnoreCase)]
    private static partial Regex GluedOn();

    [GeneratedRegex("""<a\b[^>]*?\bhref\s*=\s*(?:"(?<u>[^"]*)"|'(?<u>[^']*)'|(?<u>[^\s>]+))""", RegexOptions.IgnoreCase)]
    private static partial Regex Anchor();

    [GeneratedRegex(@"^SourceURL:(?<u>\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex CopiedFrom();

    [GeneratedRegex(@"(?:\bmagnet:\?|\bs?ftps?://|\bed2k://)", RegexOptions.IgnoreCase)]
    private static partial Regex Other();

    /// <param name="html">The same content as HTML, when the source offers it. Finds links that hide behind words.</param>
    public static FoundLinks Find(string? text, string? html = null)
    {
        var links = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int other = 0;

        if (!string.IsNullOrEmpty(html))
        {
            Uri? page = CopiedFrom().Match(html) is { Success: true } m && Uri.TryCreate(m.Groups["u"].Value, UriKind.Absolute, out var from) && from.Scheme is "http" or "https" ? from : null;
            // The clipboard wraps the copied part; what surrounds it was not selected.
            int start = html.IndexOf("<!--StartFragment", StringComparison.OrdinalIgnoreCase), end = html.LastIndexOf("<!--EndFragment", StringComparison.OrdinalIgnoreCase);
            string part = start >= 0 && end > start ? html[start..end] : html;
            foreach (Match a in Anchor().Matches(part))
            {
                string target = WebUtility.HtmlDecode(a.Groups["u"].Value).Trim();
                if (target.Length == 0 || target[0] == '#') continue;
                if (Other().IsMatch(target)) { other++; continue; }
                if (Uri.TryCreate(target, UriKind.Absolute, out var full) && full.Scheme is "http" or "https") Add(target.Any(char.IsWhiteSpace) ? full.AbsoluteUri : target);
                else if (page is not null && !target.Contains(':') && Uri.TryCreate(page, target, out var joined)) Add(joined.AbsoluteUri);
            }
        }
        if (!string.IsNullOrEmpty(text))
        {
            foreach (Match m in InText().Matches(text))
            {
                int from = 0;
                foreach (Match next in GluedOn().Matches(m.Value)) { Add(Tidy(m.Value[from..next.Index])); from = next.Index; }
                Add(Tidy(m.Value[from..]));
            }
            if (other == 0) other = Other().Count(text);
        }
        return new FoundLinks(links, other);

        void Add(string link)
        {
            if (links.Count >= Most) return;
            if (link.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) link = "https://" + link;
            if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0) return;
            if (seen.Add(uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped))) links.Add(link);
        }
    }

    /// <summary>Takes off the punctuation of the sentence around a link, but keeps "file_(1).zip" and "Movie[1080p].mkv".</summary>
    private static string Tidy(string link)
    {
        int tag = link.IndexOf("[/", StringComparison.Ordinal); // forum code: [url]…[/url]
        if (tag > 0) link = link[..tag];
        int quote = link.IndexOf("',", StringComparison.Ordinal); // a list in program code: '…','…'
        if (quote > 0) link = link[..quote];
        while (link.Length > 0)
        {
            char last = link[^1];
            bool drop = ".,;:!?*'…،؛؟".Contains(last)
                || last == ')' && link.Count(c => c == '(') < link.Count(c => c == ')')
                || last == ']' && link.Count(c => c == '[') < link.Count(c => c == ']');
            if (!drop) break;
            link = link[..^1];
        }
        return link;
    }
}
