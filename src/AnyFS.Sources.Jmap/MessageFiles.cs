using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace AnyFS.Sources.Jmap;

/// <summary>
/// What a message's folder holds besides message.eml (docs/spec.md 4.1, 5): message.md made from the email, and its
/// attachments by the names they show under. Made when the folder is first opened; its listing is kept for good, since an
/// email never changes.
/// </summary>
internal sealed record MessageFiles(byte[] Markdown, IReadOnlyList<(JPart Part, string Name)> Attachments)
{
    public static MessageFiles Build(JEmailFull email)
    {
        var named = AttachmentNames.For(email.Attachments);
        return new MessageFiles(MessageMarkdown.Build(email, named), named);
    }

    public ItemListing Listing => new(Markdown.Length, [.. Attachments.Select(a => new ListedFile(a.Name, a.Part.Size, a.Part.BlobId, a.Part.Type))]);
}

/// <summary>
/// The names a message's attachments show under (MIRRORED from AnyFS's Outlook source, ItemFiles.cs AttachmentNames, at the
/// commit MailNames.cs names): safe for a path, told apart from each other, a nameless one numbered. An attached message is
/// an .eml, as Outlook's are.
/// </summary>
internal static class AttachmentNames
{
    public static List<(JPart Part, string Name)> For(IReadOnlyList<JPart> parts)
    {
        var named = new List<(JPart, string)>(parts.Count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unnamed = 0;
        foreach (var part in parts)
        {
            if (part.BlobId is null)
            {
                continue;
            }

            var raw = string.IsNullOrWhiteSpace(part.Name) ? $"attachment {++unnamed}" : part.Name;
            if (part.IsMessage && !raw.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
            {
                raw += ".eml";
            }

            var name = MailNames.FileName(raw);
            if (!used.Add(name))
            {
                for (var n = 2; ; n++)
                {
                    var candidate = MailNames.NumberedFile(name, n);
                    if (used.Add(candidate))
                    {
                        name = candidate;
                        break;
                    }
                }
            }

            named.Add((part, name));
        }

        return named;
    }
}

/// <summary>
/// A message as Markdown in the shape of AnyFS's Outlook source (MessageMarkdown.cs there): a title, a block of
/// <c>**Label:** value</c> lines (From, To, Cc, Bcc for a draft, Date, Sent where it differs, Importance, Status, the
/// attachments as links), a rule, then the body: the HTML converted (<see cref="MailHtml"/>), <c>cid:</c> images pointed at
/// the attachments folder; the plain text where there is no HTML. Keywords, mailboxes and threads are left out, so that the
/// file never changes (docs/spec.md 5).
/// </summary>
internal static partial class MessageMarkdown
{
    public const string Truncated = "*(The body is longer than AnyFS reads of it here: message.eml holds it whole.)*";
    public const string EncodingProblem = "*(Part of the body could not be decoded: message.eml holds it as it was sent.)*";

    public static byte[] Build(JEmailFull email, IReadOnlyList<(JPart Part, string Name)> attachments)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(string.IsNullOrWhiteSpace(email.Subject) ? MailNames.NoSubject : email.Subject.Trim()).Append("\n\n");
        Line(sb, "From", Join(email.From));
        Line(sb, "To", Join(email.To));
        Line(sb, "Cc", Join(email.Cc));
        Line(sb, "Bcc", email.Draft ? Join(email.Bcc) : null);
        Line(sb, "Date", Date(email.ReceivedAt));
        if (email.SentAt is { } sent && (email.ReceivedAt - sent).Duration() > TimeSpan.FromMinutes(1))
        {
            Line(sb, "Sent", Date(sent));
        }

        Line(sb, "Importance", Importance(email.Importance, email.Priority));
        Line(sb, "Status", email.Draft ? "draft, never sent" : null);
        if (attachments.Count > 0)
        {
            Line(sb, "Attachments", string.Join(", ", attachments.Select(a => $"[{Escape(a.Name)}]({Link(a.Name)})" + (a.Part.IsMessage ? " (a message)" : $" ({Size(a.Part.Size)})"))));
        }

        sb.Append("\n---\n\n");
        sb.Append(Body(email, attachments));
        sb.Append('\n');
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>
    /// The body as Markdown. htmlBody is what is read (fetchHTMLBodyValues): it holds the HTML where the message has some,
    /// and its plain text where it has none (RFC 8621 4.1.4), so one fetch serves both.
    /// </summary>
    public static string Body(JEmailFull email, IReadOnlyList<(JPart Part, string Name)> attachments)
    {
        var parts = (email.HtmlBody.Count > 0 ? email.HtmlBody : email.TextBody)
            .Where(p => p.PartId is not null && email.BodyValues.ContainsKey(p.PartId) && p.Type is "text/html" or "text/plain")
            .ToList();
        var truncated = parts.Any(p => email.BodyValues[p.PartId!].IsTruncated);
        var problem = parts.Any(p => email.BodyValues[p.PartId!].IsEncodingProblem);
        string body;
        if (parts.Any(p => p.Type == "text/html"))
        {
            var html = new StringBuilder();
            foreach (var p in parts)
            {
                var value = email.BodyValues[p.PartId!].Value;
                html.Append(p.Type == "text/html" ? value : "<pre>" + WebUtility.HtmlEncode(value) + "</pre>");
            }

            body = FromHtml(html.ToString(), attachments);
        }
        else
        {
            body = string.Join("\n\n", parts.Select(p => email.BodyValues[p.PartId!].Value.ReplaceLineEndings("\n").Trim()).Where(t => t.Length > 0));
        }

        var notes = new List<string>();
        if (problem)
        {
            notes.Add(EncodingProblem);
        }

        if (truncated)
        {
            notes.Add(Truncated);
        }

        return notes.Count == 0 ? body : (body.Length == 0 ? "" : body + "\n\n") + string.Join("\n\n", notes);
    }

    private static string FromHtml(string html, IReadOnlyList<(JPart Part, string Name)> attachments)
    {
        var byContentId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (part, name) in attachments)
        {
            if (part.Cid is { } cid)
            {
                byContentId.TryAdd(cid.Trim().Trim('<', '>'), name);
            }
        }

        if (byContentId.Count > 0)
        {
            html = CidReference().Replace(html, m => byContentId.TryGetValue(Uri.UnescapeDataString(m.Groups[2].Value), out var file) ? m.Groups[1].Value + Link(file) : m.Value);
        }

        var markdown = MailHtml.ToMarkdown(html, baseUri: null);
        return BlankLines().Replace(markdown.Replace("\r\n", "\n", StringComparison.Ordinal), "\n\n").Trim();
    }

    /// <summary>"high" or "low" from an Importance header, else from X-Priority (1 and 2 high, 4 and 5 low); null for normal.</summary>
    internal static string? Importance(string? importance, string? priority)
    {
        var i = importance?.Trim().ToLowerInvariant();
        if (i is "high" or "low")
        {
            return i;
        }

        return priority?.Trim() is { Length: > 0 } p ? p[0] switch
        {
            '1' or '2' => "high",
            '4' or '5' => "low",
            _ => null,
        } : null;
    }

    private static void Line(StringBuilder sb, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            sb.Append("**").Append(label).Append(":** ").Append(value.ReplaceLineEndings(" ").Trim()).Append("  \n");
        }
    }

    private static string? Join(IEnumerable<Address> addresses)
    {
        var list = addresses.Select(a => a.ToString()).Where(s => s.Length > 0).ToList();
        return list.Count == 0 ? null : string.Join("; ", list);
    }

    private static string Date(DateTimeOffset time) => time.ToLocalTime().ToString("ddd d MMM yyyy HH:mm (UTCzzz)", CultureInfo.InvariantCulture);

    /// <summary>A link into the attachments folder, the name percent-encoded so spaces and brackets survive Markdown.</summary>
    private static string Link(string fileName) => MailNames.AttachmentsFolder + "/" + Uri.EscapeDataString(fileName);

    private static string Escape(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal);

    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.#} MB"),
    };

    [GeneratedRegex("""((?:src|href|background)\s*=\s*["']?)cid:([^"'\s>)]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex CidReference();

    [GeneratedRegex(@"\n[ \t]*\n(?:[ \t]*\n)+")]
    private static partial Regex BlankLines();
}
