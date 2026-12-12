using System.Diagnostics;
using System.Net;
using System.Text;
using TaskBoard.RunTokens;

namespace TaskBoard.WebReader;

/// <summary>Plain text and absolute links from one HTML page.</summary>
public sealed record PageText(string Text, IReadOnlyList<string> Links);

/// <summary>
/// A small forgiving HTML to text converter: scripts, styles and comments dropped, block elements become line breaks,
/// entities decoded, <c>&lt;a href&gt;</c> resolved against the page URL. Not a browser and never executes anything.
/// A depth cap and a CPU budget stop hostile markup.
/// </summary>
public static class HtmlText
{
    public const int MaxLinks = 200;

    private static readonly HashSet<string> Blocks = new(StringComparer.Ordinal)
    {
        "p", "div", "br", "li", "ul", "ol", "tr", "table", "h1", "h2", "h3", "h4", "h5", "h6", "section", "article",
        "header", "footer", "nav", "pre", "blockquote", "hr", "form", "main", "aside", "dd", "dt", "dl", "figure",
        "figcaption", "details", "summary", "title", "thead", "tbody", "tfoot", "address", "fieldset",
    };

    private static readonly HashSet<string> Voids = new(StringComparer.Ordinal)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    private static readonly HashSet<string> Raw = new(StringComparer.Ordinal) { "script", "style", "template", "noscript", "svg", "math" };

    public static PageText Convert(string html, string pageUrl, int maxDepth = 256, int cpuMilliseconds = 2000)
    {
        var clock = Stopwatch.StartNew();
        var text = new StringBuilder(Math.Min(html.Length, 1 << 20));
        var links = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Uri.TryCreate(pageUrl, UriKind.Absolute, out var baseUri);
        var depth = 0;
        var i = 0;
        var steps = 0;

        while (i < html.Length)
        {
            if ((++steps & 0xFFF) == 0 && clock.ElapsedMilliseconds > cpuMilliseconds) throw new ReaderException("page took too long to convert");
            var lt = html.IndexOf('<', i);
            if (lt < 0) { AppendText(text, html.AsSpan(i)); break; }
            if (lt > i) AppendText(text, html.AsSpan(i, lt - i));
            i = lt;

            if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
            {
                var end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? html.Length : end + 3;
                continue;
            }
            if (i + 1 < html.Length && (html[i + 1] == '!' || html[i + 1] == '?'))
            {
                var end = html.IndexOf('>', i + 1);
                i = end < 0 ? html.Length : end + 1;
                continue;
            }

            var closing = i + 1 < html.Length && html[i + 1] == '/';
            var nameStart = i + (closing ? 2 : 1);
            var p = nameStart;
            while (p < html.Length && (char.IsLetterOrDigit(html[p]) || html[p] == '-' || html[p] == ':')) p++;
            if (p == nameStart)
            {
                // A lone '<' in text.
                text.Append('<');
                i++;
                continue;
            }
            var name = html.Substring(nameStart, p - nameStart).ToLowerInvariant();

            // Find the end of the tag, honouring quoted attribute values.
            var q = p;
            char quote = '\0';
            while (q < html.Length)
            {
                var c = html[q];
                if (quote != '\0') { if (c == quote) quote = '\0'; }
                else if (c == '"' || c == '\'') quote = c;
                else if (c == '>') break;
                q++;
            }
            var attrs = html.AsSpan(p, Math.Min(q, html.Length) - p);
            var selfClosing = attrs.Length > 0 && attrs[^1] == '/';
            i = q < html.Length ? q + 1 : html.Length;

            if (closing)
            {
                if (!Voids.Contains(name) && depth > 0) depth--;
                if (Blocks.Contains(name)) Newline(text);
                continue;
            }

            if (Raw.Contains(name) && !selfClosing)
            {
                var endTag = FindCloseTag(html, name, i);
                i = endTag;
                continue;
            }

            if (name == "a" && links.Count < MaxLinks && FindAttribute(attrs, "href") is { } href && baseUri is not null)
            {
                if (TryResolve(baseUri, WebUtility.HtmlDecode(href), out var absolute) && seen.Add(absolute))
                    links.Add(absolute);
            }

            if (Blocks.Contains(name)) Newline(text);
            if (!Voids.Contains(name) && !selfClosing)
            {
                depth++;
                if (depth > maxDepth) throw new ReaderException("page markup is nested too deeply");
            }
        }

        return new PageText(Tidy(text.ToString()), links);
    }

    private static void Newline(StringBuilder sb)
    {
        if (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
    }

    private static int FindCloseTag(string html, string name, int from)
    {
        var needle = "</" + name;
        var at = from;
        while (true)
        {
            var found = html.IndexOf(needle, at, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return html.Length;
            var after = found + needle.Length;
            if (after >= html.Length || !char.IsLetterOrDigit(html[after]))
            {
                var gt = html.IndexOf('>', after);
                return gt < 0 ? html.Length : gt + 1;
            }
            at = after;
        }
    }

    private static string? FindAttribute(ReadOnlySpan<char> attrs, string wanted)
    {
        var s = attrs.ToString();
        var i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == '/')) i++;
            var start = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '=' && s[i] != '/') i++;
            if (i == start) { i++; continue; }
            var key = s[start..i].ToLowerInvariant();
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            string? value = null;
            if (i < s.Length && s[i] == '=')
            {
                i++;
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                if (i < s.Length && (s[i] == '"' || s[i] == '\''))
                {
                    var q = s[i++];
                    var vs = i;
                    while (i < s.Length && s[i] != q) i++;
                    value = s[vs..i];
                    if (i < s.Length) i++;
                }
                else
                {
                    var vs = i;
                    while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
                    value = s[vs..i];
                }
            }
            if (key == wanted) return value;
        }
        return null;
    }

    private static bool TryResolve(Uri baseUri, string href, out string absolute)
    {
        absolute = "";
        href = href.Trim();
        if (href.Length == 0 || href.Length > UrlCanonical.MaxLength || href[0] == '#') return false;
        if (!Uri.TryCreate(baseUri, href, out var resolved)) return false;
        if (UrlCanonical.Canonical(resolved.AbsoluteUri) is not { } canonical) return false;
        absolute = canonical;
        return true;
    }

    private static void AppendText(StringBuilder sb, ReadOnlySpan<char> raw)
    {
        var decoded = WebUtility.HtmlDecode(raw.ToString());
        foreach (var c in decoded)
        {
            if (char.IsWhiteSpace(c)) { if (sb.Length > 0 && sb[^1] is not (' ' or '\n')) sb.Append(' '); }
            else sb.Append(c);
        }
    }

    /// <summary>Trims each line, drops runs of blank lines and strips control characters except tab and newline.</summary>
    public static string Tidy(string text)
    {
        var lines = text.Split('\n');
        var sb = new StringBuilder(text.Length);
        var blank = 0;
        foreach (var raw in lines)
        {
            var line = StripControl(raw).Trim();
            if (line.Length == 0) { blank++; continue; }
            if (sb.Length > 0) sb.Append(blank > 0 ? "\n\n" : "\n");
            blank = 0;
            sb.Append(line);
        }
        return sb.ToString();
    }

    public static string StripControl(string s)
    {
        var needs = false;
        foreach (var c in s) if (char.IsControl(c) && c != '\t' && c != '\n') { needs = true; break; }
        if (!needs) return s;
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) if (!char.IsControl(c) || c == '\t' || c == '\n') sb.Append(c);
        return sb.ToString();
    }
}
