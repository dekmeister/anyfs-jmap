using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace AnyFS.Sources.Jmap;

/// <summary>
/// A message's HTML body as Markdown (docs/spec.md 5): taken from anyfs-wordpress's WpHtml (a converter with nothing beyond
/// the framework the trimmed host carries, which a plugin needs) and tuned for mail: a mail's tables are its layout, so
/// they are read as blocks and lines rather than Markdown tables; its head, styles and comments are dropped, and so are
/// images that are pixels (1x1, the tracking kind) or carried inline as data. A built-in source would use
/// <c>AnyFS.Sources.Common.HtmlMarkdown</c>, as Outlook's does.
/// </summary>
internal static partial class MailHtml
{
    /// <summary>Text with every tag dropped (entities left as they are).</summary>
    public static string StripTags(string html) => Tag().Replace(Hidden().Replace(html ?? "", ""), "");

    /// <summary>
    /// The Markdown of <paramref name="html"/>; relative links and images resolved against <paramref name="baseUri"/>, then
    /// handed to <paramref name="relink"/> (the address, and an image's class) for a link of the source's own instead: a file in
    /// the tree, say. Null from it keeps the address.
    /// </summary>
    public static string ToMarkdown(string? html, Uri? baseUri, Func<string, string?, string?>? relink = null)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return "";
        }

        var w = new Writer(baseUri, relink);
        var text = Hidden().Replace(html, "");
        var at = 0;
        foreach (Match m in Tag().Matches(text))
        {
            if (m.Index > at)
            {
                w.Text(text[at..m.Index]);
            }

            w.Element(m.Groups["close"].Success, m.Groups["name"].Value.ToLowerInvariant(), m.Groups["attrs"].Value, m.Value.EndsWith("/>", StringComparison.Ordinal));
            at = m.Index + m.Length;
        }

        if (at < text.Length)
        {
            w.Text(text[at..]);
        }

        return w.Result();
    }

    /// <summary>Markdown's own characters in running text, escaped where they would start or change something.</summary>
    internal static string Escape(string text) => MarkdownChars().Replace(text, @"\$0");

    private sealed class Writer(Uri? baseUri, Func<string, string?, string?>? relink)
    {
        private readonly StringBuilder _out = new();
        private readonly Stack<(bool Ordered, int Next)> _lists = new();
        private readonly Stack<string?> _links = new();
        private int _quote;
        private int _pre;
        private StringBuilder? _preText;

        public void Text(string raw)
        {
            var decoded = WebUtility.HtmlDecode(raw);
            if (_pre > 0)
            {
                _preText?.Append(decoded);
                return;
            }

            var collapsed = Space().Replace(decoded, " ");
            if (collapsed.Length == 0)
            {
                return;
            }

            // white space at the start of a line says nothing in Markdown, and may say "code" where it is four spaces
            if (AtLineStart() && collapsed[0] == ' ')
            {
                collapsed = collapsed.TrimStart();
            }

            _out.Append(Escape(collapsed));
        }

        public void Element(bool close, string name, string attrs, bool selfClosed)
        {
            if (_pre > 0 && name != "pre")
            {
                // inside code everything but the end of it is text (a <br> is a line)
                if (name == "br")
                {
                    _preText?.Append('\n');
                }

                return;
            }

            switch (name)
            {
                case "p" or "div" or "section" or "article" or "header" or "footer" or "main" or "aside" or "figure" or "address" or "details" or "summary" or "dl":
                    Block();
                    break;
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                    Block();
                    if (!close)
                    {
                        _out.Append('#', name[1] - '0').Append(' ');
                    }

                    break;
                case "br":
                    _out.Append("  ");
                    Line();
                    break;
                case "hr":
                    Block();
                    _out.Append("---");
                    Block();
                    break;
                case "strong" or "b":
                    _out.Append("**");
                    break;
                case "em" or "i" or "cite":
                    _out.Append('*');
                    break;
                case "del" or "s" or "strike":
                    _out.Append("~~");
                    break;
                case "code" or "kbd" or "samp":
                    _out.Append('`');
                    break;
                case "a":
                    if (!close)
                    {
                        var href = Relink(Resolve(Attr(attrs, "href")), null);
                        _links.Push(href);
                        if (href is not null)
                        {
                            _out.Append('[');
                        }
                    }
                    else if (_links.Count > 0 && _links.Pop() is { } href)
                    {
                        _out.Append("](").Append(Target(href)).Append(')');
                    }

                    break;
                case "img":
                    if (IsPixel(attrs) || (Attr(attrs, "src")?.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        break;
                    }

                    if (Relink(Resolve(Attr(attrs, "src")), Attr(attrs, "class")) is { } src)
                    {
                        _out.Append("![").Append(Escape(Space().Replace(WebUtility.HtmlDecode(Attr(attrs, "alt") ?? ""), " ").Trim())).Append("](").Append(Target(src)).Append(')');
                    }

                    break;
                case "iframe" or "video" or "audio" or "source" or "embed":
                    if (!close && Resolve(Attr(attrs, "src")) is { } media)
                    {
                        Block();
                        _out.Append('[').Append(name == "iframe" ? "Embedded content" : name == "audio" ? "Audio" : "Video").Append("](").Append(Target(media)).Append(')');
                        Block();
                    }

                    break;
                case "figcaption":
                    if (!close)
                    {
                        Line();
                        _out.Append('*');
                    }
                    else
                    {
                        TrimEndSpaces();
                        _out.Append('*');
                        Line();
                    }

                    break;
                case "blockquote":
                    Block();
                    _quote = Math.Max(0, _quote + (close ? -1 : 1));
                    Block();
                    break;
                case "pre":
                    if (!close)
                    {
                        Block();
                        _pre++;
                        _preText = new StringBuilder();
                    }
                    else if (_pre > 0 && --_pre == 0)
                    {
                        var code = (_preText?.ToString() ?? "").Trim('\n');
                        var fence = code.Contains("```", StringComparison.Ordinal) ? "~~~~" : "```";
                        _out.Append(fence);
                        Line();
                        foreach (var line in code.Split('\n'))
                        {
                            _out.Append(line.TrimEnd('\r'));
                            Line();
                        }

                        _out.Append(fence);
                        Block();
                        _preText = null;
                    }

                    break;
                case "ul" or "ol":
                    if (!close)
                    {
                        if (_lists.Count == 0)
                        {
                            Block();
                        }

                        _lists.Push((name == "ol", int.TryParse(Attr(attrs, "start"), out var start) ? start : 1));
                    }
                    else if (_lists.Count > 0)
                    {
                        _lists.Pop();
                        if (_lists.Count == 0)
                        {
                            Block();
                        }
                    }

                    break;
                case "li":
                    if (!close)
                    {
                        Line();
                        var depth = Math.Max(_lists.Count - 1, 0);
                        _out.Append(' ', depth * 2);
                        if (_lists.Count > 0 && _lists.Peek().Ordered)
                        {
                            var (ordered, next) = _lists.Pop();
                            _lists.Push((ordered, next + 1));
                            _out.Append(next).Append(". ");
                        }
                        else
                        {
                            _out.Append("- ");
                        }
                    }

                    break;
                case "dt":
                    Line();
                    if (!close)
                    {
                        _out.Append("**");
                    }
                    else
                    {
                        TrimEndSpaces();
                        _out.Append("**");
                    }

                    break;
                case "dd":
                    Line();
                    if (!close)
                    {
                        _out.Append(": ");
                    }

                    break;
                case "table":
                    Block();
                    break;
                case "tr":
                    if (close)
                    {
                        Line();
                    }

                    break;
                case "td" or "th":
                    if (close)
                    {
                        TrimEndSpaces();
                        _out.Append(' ');
                    }

                    break;
                default:
                    break;
            }
        }

        public string Result()
        {
            var text = _out.ToString();
            text = TrailingSpaces().Replace(text, m => m.Value.StartsWith("  ", StringComparison.Ordinal) && !m.Value.StartsWith("   ", StringComparison.Ordinal) ? "  \n" : "\n");
            text = BlankLines().Replace(text, "\n\n");
            return TidyQuotes(text).Trim('\n', ' ');
        }

        /// <summary>
        /// A quote's empty lines (<c>&gt;</c> alone) as Markdown wants them: one between its paragraphs, none at its start or
        /// end. The blocks inside a quote each start and end with one, so they come out in runs.
        /// </summary>
        private static string TidyQuotes(string text)
        {
            var kept = new List<string>();
            foreach (var line in text.Split('\n'))
            {
                if (EmptyQuote().IsMatch(line) && (kept.Count == 0 || !kept[^1].StartsWith('>') || EmptyQuote().IsMatch(kept[^1])))
                {
                    continue;
                }

                kept.Add(line);
            }

            for (var i = kept.Count - 1; i >= 0; i--)
            {
                if (EmptyQuote().IsMatch(kept[i]) && (i == kept.Count - 1 || !kept[i + 1].StartsWith('>')))
                {
                    kept.RemoveAt(i);
                }
            }

            return string.Join('\n', kept);
        }

        /// <summary>A tracking pixel: an image one pixel (or none) wide or high.</summary>
        private static bool IsPixel(string attrs)
            => Attr(attrs, "width")?.Trim() is "0" or "1" or "1px" || Attr(attrs, "height")?.Trim() is "0" or "1" or "1px";

        private string? Resolve(string? address)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                return null;
            }

            address = WebUtility.HtmlDecode(address.Trim());
            if (address.StartsWith('#') || address.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                return address.StartsWith('#') ? address : null;
            }

            return baseUri is not null && Uri.TryCreate(baseUri, address, out var absolute) ? absolute.AbsoluteUri : address;
        }

        private string? Relink(string? address, string? cssClass)
            => address is null || relink is null || address.StartsWith('#') ? address : relink(address, cssClass) ?? address;

        private static string Target(string address) => address.Contains(' ', StringComparison.Ordinal) || address.Contains(')', StringComparison.Ordinal) ? $"<{address}>" : address;

        private bool AtLineStart() => _out.Length == 0 || _out[^1] == '\n' || EndsWithPrefix();

        private bool EndsWithPrefix()
        {
            var prefix = Prefix();
            return prefix.Length > 0 && _out.Length >= prefix.Length && _out.ToString(_out.Length - prefix.Length, prefix.Length) == prefix
                && (_out.Length == prefix.Length || _out[_out.Length - prefix.Length - 1] == '\n');
        }

        private string Prefix() => _quote == 0 ? "" : string.Concat(Enumerable.Repeat("> ", _quote));

        private void TrimEndSpaces()
        {
            while (_out.Length > 0 && _out[^1] == ' ')
            {
                _out.Length--;
            }
        }

        /// <summary>A new line, quoted as deep as the quote it is in.</summary>
        private void Line()
        {
            if (_out.Length == 0 || (_out[^1] == '\n' && _quote == 0) || EndsWithPrefix())
            {
                return;
            }

            if (!(_out.Length >= 2 && _out[^1] == ' ' && _out[^2] == ' '))
            {
                TrimEndSpaces();
            }

            _out.Append('\n').Append(Prefix());
        }

        /// <summary>A blank line between blocks (at the very start, only the quote's marker where it is in one).</summary>
        private void Block()
        {
            if (_out.Length == 0 || (_quote > 0 && _out.Length == Prefix().Length && _out.ToString() == Prefix()))
            {
                _out.Clear().Append(Prefix());
                return;
            }

            TrimEndSpaces();
            var prefix = Prefix().TrimEnd();
            _out.Append('\n').Append(prefix).Append('\n').Append(Prefix());
        }

        private static string? Attr(string attrs, string name)
        {
            foreach (Match m in Attribute().Matches(attrs))
            {
                if (m.Groups["name"].Value.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return m.Groups["dq"].Success ? m.Groups["dq"].Value : m.Groups["sq"].Success ? m.Groups["sq"].Value : m.Groups["bare"].Value;
                }
            }

            return null;
        }
    }

    [GeneratedRegex(@"<(?<close>/)?(?<name>[a-zA-Z][a-zA-Z0-9]*)(?<attrs>(?:[^>""']|""[^""]*""|'[^']*')*)>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    // what is never shown: scripts, styles, comments (Outlook's conditional ones among them), templates, the head
    [GeneratedRegex(@"<!--.*?-->|<(script|style|noscript|template|head|title|xml)\b[^>]*>.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"(?<name>[a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|(?<bare>[^\s""'>]+))", RegexOptions.CultureInvariant)]
    private static partial Regex Attribute();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    [GeneratedRegex(@"[\\`*_\[\]]")]
    private static partial Regex MarkdownChars();

    [GeneratedRegex(@" +\n")]
    private static partial Regex TrailingSpaces();

    [GeneratedRegex(@"\n(?:[ ]*\n){2,}")]
    private static partial Regex BlankLines();

    [GeneratedRegex(@"^(?:[ ]*>)+[ ]*$")]
    private static partial Regex EmptyQuote();
}
