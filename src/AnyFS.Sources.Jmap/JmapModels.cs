using System.Globalization;
using System.Text.Json;

namespace AnyFS.Sources.Jmap;

/// <summary>The capability names the source uses (RFC 8620, RFC 8621).</summary>
internal static class Capabilities
{
    public const string Core = "urn:ietf:params:jmap:core";
    public const string Mail = "urn:ietf:params:jmap:mail";
}

/// <summary>The core limits a session gives (RFC 8620 2.), with what the source assumes where a server leaves one out.</summary>
internal sealed record JmapLimits(int MaxConcurrentRequests, int MaxCallsInRequest, int MaxObjectsInGet, long MaxSizeRequest)
{
    public static JmapLimits Default { get; } = new(4, 16, 500, 10_000_000);

    public static JmapLimits From(JsonElement core)
        => new(
            Clamp(Json.Long(core, "maxConcurrentRequests"), Default.MaxConcurrentRequests),
            Clamp(Json.Long(core, "maxCallsInRequest"), Default.MaxCallsInRequest),
            Clamp(Json.Long(core, "maxObjectsInGet"), Default.MaxObjectsInGet),
            Json.Long(core, "maxSizeRequest") is { } size && size > 0 ? size : Default.MaxSizeRequest);

    private static int Clamp(long? value, int fallback) => value is > 0 ? (int)Math.Min(value.Value, int.MaxValue) : fallback;

    public override string ToString()
        => FormattableString.Invariant($"{MaxConcurrentRequests} requests at a time, {MaxCallsInRequest} calls a request, {MaxObjectsInGet} objects a get");
}

/// <summary>An account the session offers (RFC 8620 1.6.2), with whether it holds mail and whether it can be changed.</summary>
internal sealed record JmapAccount(string Id, string Name, bool IsPersonal, bool HasMail, bool IsReadOnly);

/// <summary>The session resource (RFC 8620 2.): where the API is, how blobs download, the accounts, the limits.</summary>
internal sealed record JmapSession(Uri SessionUrl, Uri ApiUrl, string DownloadUrl, string? EventSourceUrl, string State, IReadOnlyList<JmapAccount> Accounts, string? PrimaryMailAccount, JmapLimits Limits)
{
    /// <summary>The session read from its JSON; null where it is not a JMAP mail server's (no core or mail capability, no API).</summary>
    public static JmapSession? From(JsonElement root, Uri sessionUrl)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("capabilities", out var caps) || caps.ValueKind != JsonValueKind.Object
            || !caps.TryGetProperty(Capabilities.Core, out var core) || !caps.TryGetProperty(Capabilities.Mail, out _))
        {
            return null;
        }

        if (Json.Str(root, "apiUrl") is not { Length: > 0 } api || !Uri.TryCreate(sessionUrl, api, out var apiUrl) || Json.Str(root, "downloadUrl") is not { Length: > 0 } download)
        {
            return null;
        }

        var accounts = new List<JmapAccount>();
        if (root.TryGetProperty("accounts", out var list) && list.ValueKind == JsonValueKind.Object)
        {
            foreach (var account in list.EnumerateObject())
            {
                var a = account.Value;
                var hasMail = a.TryGetProperty("accountCapabilities", out var ac) && ac.ValueKind == JsonValueKind.Object && ac.TryGetProperty(Capabilities.Mail, out _);
                accounts.Add(new JmapAccount(account.Name, Json.Str(a, "name") ?? account.Name, Json.Bool(a, "isPersonal") ?? false, hasMail, Json.Bool(a, "isReadOnly") ?? false));
            }
        }

        string? primary = null;
        if (root.TryGetProperty("primaryAccounts", out var primaries) && primaries.ValueKind == JsonValueKind.Object)
        {
            primary = Json.Str(primaries, Capabilities.Mail);
        }

        // the download template may be relative to the session, like the API: it is resolved once filled in (Download)
        return new JmapSession(sessionUrl, apiUrl, download, Json.Str(root, "eventSourceUrl"), Json.Str(root, "state") ?? "", accounts, primary, JmapLimits.From(core));
    }

    /// <summary>A blob's download address, from the template (RFC 6570 level 1: each value percent-encoded).</summary>
    public Uri Download(string accountId, string blobId, string type, string name)
    {
        var url = DownloadUrl
            .Replace("{accountId}", Uri.EscapeDataString(accountId), StringComparison.Ordinal)
            .Replace("{blobId}", Uri.EscapeDataString(blobId), StringComparison.Ordinal)
            .Replace("{type}", Uri.EscapeDataString(type), StringComparison.Ordinal)
            .Replace("{name}", Uri.EscapeDataString(name), StringComparison.Ordinal);
        return new Uri(SessionUrl, url);
    }
}

/// <summary>A mailbox (RFC 8621 2.): what the tree needs of it. Counts are left out, so that a new message does not change it.</summary>
internal sealed record JMailbox(string Id, string Name, string? ParentId, string? Role, long SortOrder)
{
    public const string Properties = "id,name,parentId,role,sortOrder";

    public static JMailbox? From(JsonElement e)
        => Json.Str(e, "id") is { Length: > 0 } id
            ? new JMailbox(id, Json.Str(e, "name") ?? "", Json.Str(e, "parentId"), Json.Str(e, "role"), Json.Long(e, "sortOrder") ?? 0)
            : null;
}

/// <summary>
/// An email as the index keeps it (docs/spec.md 7.1): what its folder is named and filed by, and its raw size. Never a body.
/// Keywords other than $draft are left out: a message read or flagged changes nothing shown.
/// </summary>
internal sealed record JEmail(string Id, string BlobId, string[] MailboxIds, DateTimeOffset ReceivedAt, DateTimeOffset? SentAt, long Size, string? FromName, string? FromEmail, string? Subject, bool HasAttachment, bool Draft)
{
    public static readonly string[] Properties = ["id", "blobId", "mailboxIds", "receivedAt", "sentAt", "size", "from", "subject", "hasAttachment", "keywords"];

    /// <summary>The sender a folder is named by: the name, else the address.</summary>
    public string? Sender => string.IsNullOrWhiteSpace(FromName) ? FromEmail : FromName;

    public static JEmail? From(JsonElement e)
    {
        if (Json.Str(e, "id") is not { Length: > 0 } id || Json.Str(e, "blobId") is not { Length: > 0 } blob)
        {
            return null;
        }

        var mailboxes = e.TryGetProperty("mailboxIds", out var m) && m.ValueKind == JsonValueKind.Object
            ? m.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.True).Select(p => p.Name).Order(StringComparer.Ordinal).ToArray()
            : [];
        var from = Address.List(e, "from").FirstOrDefault();
        var draft = e.TryGetProperty("keywords", out var k) && k.ValueKind == JsonValueKind.Object && k.TryGetProperty("$draft", out var d) && d.ValueKind == JsonValueKind.True;
        return new JEmail(id, blob, mailboxes, Json.Date(e, "receivedAt") ?? DateTimeOffset.UnixEpoch, Json.Date(e, "sentAt"), Json.Long(e, "size") ?? 0,
            from?.Name, from?.Email, Json.Str(e, "subject"), Json.Bool(e, "hasAttachment") ?? false, draft);
    }

    /// <summary>Whether it is shown the same: everything but the order its mailboxes came in.</summary>
    public bool SameAs(JEmail other)
        => Id == other.Id && BlobId == other.BlobId && MailboxIds.SequenceEqual(other.MailboxIds) && ReceivedAt == other.ReceivedAt && SentAt == other.SentAt
            && Size == other.Size && FromName == other.FromName && FromEmail == other.FromEmail && Subject == other.Subject && HasAttachment == other.HasAttachment && Draft == other.Draft;
}

/// <summary>An address (RFC 8621 4.1.2.3).</summary>
internal sealed record Address(string? Name, string? Email)
{
    /// <summary>"Name &lt;address&gt;", or whichever is there (as Outlook's MailAddress).</summary>
    public override string ToString()
    {
        if (string.IsNullOrWhiteSpace(Email))
        {
            return Name?.Trim() ?? "";
        }

        return string.IsNullOrWhiteSpace(Name) || string.Equals(Name.Trim(), Email, StringComparison.OrdinalIgnoreCase) ? Email : $"{Name.Trim()} <{Email}>";
    }

    public static List<Address> List(JsonElement e, string property)
    {
        var list = new List<Address>();
        if (e.TryGetProperty(property, out var a) && a.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in a.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    var address = new Address(Json.Str(item, "name"), Json.Str(item, "email"));
                    if (!string.IsNullOrWhiteSpace(address.Name) || !string.IsNullOrWhiteSpace(address.Email))
                    {
                        list.Add(address);
                    }
                }
            }
        }

        return list;
    }
}

/// <summary>A body part (RFC 8621 4.1.4), as the leaves of textBody, htmlBody and attachments give them.</summary>
internal sealed record JPart(string? PartId, string? BlobId, long Size, string? Name, string Type, string? Charset, string? Disposition, string? Cid)
{
    public static readonly string[] Properties = ["partId", "blobId", "size", "name", "type", "charset", "disposition", "cid"];

    public bool IsMessage => Type.Equals("message/rfc822", StringComparison.OrdinalIgnoreCase);

    public static List<JPart> List(JsonElement e, string property)
    {
        var list = new List<JPart>();
        if (e.TryGetProperty(property, out var a) && a.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in a.EnumerateArray())
            {
                if (p.ValueKind == JsonValueKind.Object)
                {
                    list.Add(new JPart(Json.Str(p, "partId"), Json.Str(p, "blobId"), Json.Long(p, "size") ?? 0, Json.Str(p, "name"),
                        Json.Str(p, "type")?.ToLowerInvariant() ?? "application/octet-stream", Json.Str(p, "charset"), Json.Str(p, "disposition"), Json.Str(p, "cid")));
                }
            }
        }

        return list;
    }
}

/// <summary>A body value (RFC 8621 4.1.4): a text part's decoded content.</summary>
internal sealed record JBodyValue(string Value, bool IsTruncated, bool IsEncodingProblem);

/// <summary>An email as its folder's files are made from it: the headers the Markdown shows, its parts and their text.</summary>
internal sealed record JEmailFull(
    string Id,
    string BlobId,
    long Size,
    DateTimeOffset ReceivedAt,
    DateTimeOffset? SentAt,
    string? Subject,
    List<Address> From,
    List<Address> To,
    List<Address> Cc,
    List<Address> Bcc,
    bool Draft,
    string? Importance,
    string? Priority,
    List<JPart> TextBody,
    List<JPart> HtmlBody,
    List<JPart> Attachments,
    IReadOnlyDictionary<string, JBodyValue> BodyValues)
{
    public static readonly string[] Properties =
    [
        "id", "blobId", "size", "receivedAt", "sentAt", "subject", "from", "to", "cc", "bcc", "keywords",
        "header:Importance:asText", "header:X-Priority:asText", "textBody", "htmlBody", "attachments", "bodyValues",
    ];

    public static JEmailFull? Parse(JsonElement e)
    {
        if (Json.Str(e, "id") is not { Length: > 0 } id)
        {
            return null;
        }

        var values = new Dictionary<string, JBodyValue>(StringComparer.Ordinal);
        if (e.TryGetProperty("bodyValues", out var bv) && bv.ValueKind == JsonValueKind.Object)
        {
            foreach (var v in bv.EnumerateObject())
            {
                values[v.Name] = new JBodyValue(Json.Str(v.Value, "value") ?? "", Json.Bool(v.Value, "isTruncated") ?? false, Json.Bool(v.Value, "isEncodingProblem") ?? false);
            }
        }

        var draft = e.TryGetProperty("keywords", out var k) && k.ValueKind == JsonValueKind.Object && k.TryGetProperty("$draft", out var d) && d.ValueKind == JsonValueKind.True;
        return new JEmailFull(id, Json.Str(e, "blobId") ?? "", Json.Long(e, "size") ?? 0, Json.Date(e, "receivedAt") ?? DateTimeOffset.UnixEpoch, Json.Date(e, "sentAt"),
            Json.Str(e, "subject"), Address.List(e, "from"), Address.List(e, "to"), Address.List(e, "cc"), Address.List(e, "bcc"), draft,
            Json.Str(e, "header:Importance:asText"), Json.Str(e, "header:X-Priority:asText"),
            JPart.List(e, "textBody"), JPart.List(e, "htmlBody"), JPart.List(e, "attachments"), values);
    }
}

/// <summary>Reading JSON leniently: a property of another type than expected is absent.</summary>
internal static class Json
{
    public static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static long? Long(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    public static bool? Bool(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    public static DateTimeOffset? Date(JsonElement e, string name)
        => Str(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    public static List<string> Strings(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];
}
