using System.Text;
using System.Text.RegularExpressions;

namespace Papyra.Api.Storage;

public static partial class ClipText
{
    public const int MaxUrlLength = 2048;
    public const int MaxTitleLength = 200;

    private static readonly HashSet<string> Tracking = new(StringComparer.OrdinalIgnoreCase)
        { "fbclid", "gclid", "dclid", "msclkid", "mc_cid", "mc_eid" };

    private static readonly HashSet<string> SafeSchemes = new(StringComparer.OrdinalIgnoreCase)
        { "http", "https", "mailto", "tel" };

    [GeneratedRegex(@"^[\s>]*(`{3,}|~{3,})")]
    private static partial Regex Fence();

    [GeneratedRegex(@"(`+)(?:(?!\1).)+?\1")]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"\]\(\s*(?<target><[^>\n]*>|[^)\s]+)")]
    private static partial Regex LinkTargetPattern();

    [GeneratedRegex(@"^(?<lead>\s*\[[^\]]+\]:\s*)(?<target><[^>\n]*>|\S+)")]
    private static partial Regex ReferenceDefinition();

    [GeneratedRegex(@"\b(?<name>src|href|poster)\s*=\s*(?:""(?<target>[^""]*)""|'(?<target>[^']*)')", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlAttribute();

    [GeneratedRegex(@"</?(?:script|style|iframe|object|embed|form)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ActiveTag();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.-]*:")]
    private static partial Regex HasScheme();

    [GeneratedRegex(@"\[!\[[^\]]*\]\(\s*<?(?<url>https?://[^)\s>]+)>?[^)]*\)\]\([^)]*\)")]
    private static partial Regex LinkedImage();

    [GeneratedRegex(@"!\[[^\]]*\]\(\s*<?(?<url>https?://[^)\s>]+)>?[^)]*\)")]
    private static partial Regex Image();

    public static bool TryNormalizeUrl(string? raw, out string url)
    {
        url = string.Empty;
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxUrlLength || !Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;

        var kept = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Where(p =>
        {
            var name = p.Split('=')[0];
            return !name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) && !Tracking.Contains(name);
        }).ToArray();
        var fragment = uri.Fragment.StartsWith("#/", StringComparison.Ordinal) || uri.Fragment.StartsWith("#!", StringComparison.Ordinal)
            ? uri.Fragment
            : string.Empty;
        url = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
              + (kept.Length > 0 ? "?" + string.Join('&', kept) : string.Empty)
              + fragment;
        return true;
    }

    public static string Title(string? requested, string url)
    {
        var title = string.Join(' ', (requested ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (title.Length == 0)
        {
            var uri = new Uri(url);
            title = uri.Host + (uri.AbsolutePath == "/" ? string.Empty : uri.AbsolutePath);
        }
        return title.Length > MaxTitleLength ? title[..(MaxTitleLength - 1)].TrimEnd() + "…" : title;
    }

    public static string Compose(string? note, string url, string? selection, string? markdown)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(note)) parts.Add(note.Trim());
        parts.Add($"Source: [{new Uri(url).Host}]({Escape(url)})");
        if (!string.IsNullOrWhiteSpace(selection)) parts.Add(Quote(Clean(selection.Trim(), url)));
        else if (!string.IsNullOrWhiteSpace(markdown)) parts.Add(Clean(markdown, url).Trim('\n'));
        return string.Join("\n\n", parts) + "\n";
    }

    public static string Clean(string markdown, string baseUrl)
    {
        var baseUri = new Uri(baseUrl);
        var normal = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\0", string.Empty);
        return OutsideCode(normal, text =>
        {
            text = ActiveTag().Replace(text, string.Empty);
            text = text.Replace("[[", "\\[\\[", StringComparison.Ordinal);
            text = ReferenceDefinition().Replace(text, m => m.Groups["lead"].Value + Resolve(m.Groups["target"].Value, baseUri));
            text = LinkTargetPattern().Replace(text, m => "](" + Resolve(m.Groups["target"].Value, baseUri));
            return HtmlAttribute().Replace(text, m => $"{m.Groups["name"].Value}=\"{Resolve(m.Groups["target"].Value, baseUri)}\"");
        });
    }

    public static IReadOnlyList<string> ImageUrls(string markdown)
    {
        var urls = new List<string>();
        OutsideCode(markdown, text =>
        {
            foreach (Match m in Image().Matches(text))
                if (!urls.Contains(m.Groups["url"].Value)) urls.Add(m.Groups["url"].Value);
            return text;
        });
        return urls;
    }

    public static string EmbedImages(string markdown, IReadOnlyDictionary<string, string> saved)
    {
        string Swap(Match m) => saved.TryGetValue(m.Groups["url"].Value, out var name) ? $"![[{name}]]" : m.Value;
        return OutsideCode(markdown, text => Image().Replace(LinkedImage().Replace(text, Swap), Swap));
    }

    private static string Quote(string text) =>
        string.Join('\n', text.Split('\n').Select(line => line.Length == 0 ? ">" : "> " + line));

    private static string Escape(string url) =>
        url.Replace("(", "%28", StringComparison.Ordinal).Replace(")", "%29", StringComparison.Ordinal)
           .Replace(" ", "%20", StringComparison.Ordinal);

    private static string Resolve(string raw, Uri baseUri)
    {
        var target = raw.Trim('<', '>').Trim();
        if (target.Length == 0 || target[0] == '#') return target;
        if (HasScheme().IsMatch(target))
        {
            if (!SafeSchemes.Contains(target[..target.IndexOf(':')])) return "#";
            return Escape(target);
        }
        return Uri.TryCreate(baseUri, target, out var full) && SafeSchemes.Contains(full.Scheme) ? Escape(full.AbsoluteUri) : "#";
    }

    private static string OutsideCode(string markdown, Func<string, string> change)
    {
        var lines = markdown.Split('\n');
        string? open = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var fence = Fence().Match(lines[i]);
            if (fence.Success)
            {
                var marker = fence.Groups[1].Value;
                if (open is null) open = marker;
                else if (marker[0] == open[0] && marker.Length >= open.Length) open = null;
                continue;
            }
            if (open is not null) continue;

            var line = lines[i];
            var sb = new StringBuilder();
            var from = 0;
            foreach (Match code in CodeSpan().Matches(line))
            {
                sb.Append(change(line[from..code.Index])).Append(code.Value);
                from = code.Index + code.Length;
            }
            lines[i] = sb.Append(change(line[from..])).ToString();
        }
        return string.Join('\n', lines);
    }
}
