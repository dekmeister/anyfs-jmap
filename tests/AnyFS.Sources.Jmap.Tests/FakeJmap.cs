using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AnyFS.Sources.Jmap.Tests;

/// <summary>An attachment of a fake email: its bytes are its blob.</summary>
internal sealed record FakeAttachment(string? Name, string Type, byte[] Bytes, string? Cid = null)
{
    public string BlobId { get; init; } = "B" + Guid.NewGuid().ToString("N")[..12];
}

/// <summary>
/// An email of the fake server. Every person, address and word in it is invented (example.test): no real mail, ever.
/// Its raw message (the .eml) is made from its fields, so its size is the raw message's.
/// </summary>
internal sealed class FakeEmail
{
    public string Id { get; init; } = "M" + Guid.NewGuid().ToString("N")[..12];

    public string BlobId { get; init; } = "B" + Guid.NewGuid().ToString("N")[..12];

    public HashSet<string> MailboxIds { get; init; } = [];

    public DateTimeOffset ReceivedAt { get; init; }

    public DateTimeOffset? SentAt { get; init; }

    public (string? Name, string Email)? From { get; init; }

    public List<(string? Name, string Email)> To { get; init; } = [];

    public List<(string? Name, string Email)> Cc { get; init; } = [];

    public List<(string? Name, string Email)> Bcc { get; init; } = [];

    public string? Subject { get; init; }

    public HashSet<string> Keywords { get; init; } = [];

    public string? Html { get; init; }

    public string? Text { get; init; }

    public string? Importance { get; init; }

    public List<FakeAttachment> Attachments { get; init; } = [];

    /// <summary>A body value marked truncated by the server.</summary>
    public bool TruncateBody { get; init; }

    private byte[]? _raw;

    public byte[] Raw => _raw ??= MakeRaw();

    private byte[] MakeRaw()
    {
        var sb = new StringBuilder();
        if (From is { } f)
        {
            sb.Append("From: ").Append(f.Name is null ? f.Email : $"{f.Name} <{f.Email}>").Append("\r\n");
        }

        sb.Append("Subject: ").Append(Subject ?? "").Append("\r\nMessage-ID: <").Append(Id).Append("@example.test>\r\nMIME-Version: 1.0\r\n");
        sb.Append("Content-Type: text/plain; charset=utf-8\r\n\r\n").Append(Text ?? Html ?? "").Append("\r\n");
        foreach (var a in Attachments)
        {
            sb.Append("\r\n[attachment ").Append(a.Name).Append(", ").Append(a.Bytes.Length).Append(" bytes]\r\n");
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}

/// <summary>An account of the fake server, with a change log per type that its state strings index.</summary>
internal sealed class FakeAccount(string id, string name, bool personal = true, bool readOnly = true)
{
    public string Id => id;

    public string Name => name;

    public bool IsPersonal => personal;

    public bool IsReadOnly => readOnly;

    public Dictionary<string, JsonObject> Mailboxes { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, FakeEmail> Emails { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, int> State { get; } = new() { ["Mailbox"] = 0, ["Email"] = 0 };

    /// <summary>The changes, in order: the state each made, the type, the id, created/updated/destroyed.</summary>
    public List<(int State, string Type, string Id, char Kind)> Log { get; } = [];

    /// <summary>The oldest state changes can be calculated from; below it, cannotCalculateChanges.</summary>
    public Dictionary<string, int> HistoryFrom { get; } = new() { ["Mailbox"] = 0, ["Email"] = 0 };

    public void Change(string type, string id, char kind)
    {
        State[type]++;
        Log.Add((State[type], type, id, kind));
    }
}

/// <summary>
/// A JMAP server in memory (RFC 8620, RFC 8621), answering as a server does: the well-known redirect and the session,
/// method calls with back-references, Mailbox/get|changes, Email/query|get|changes with real state strings, and blob
/// downloads with or without ranges. It holds the client to its limits (and counts any call past them), and can be told
/// to fail: a 401, a 429 with Retry-After, a limit problem, history forgotten.
/// </summary>
internal sealed class FakeJmap : HttpMessageHandler
{
    public const string Token = "test-token-not-a-real-one";
    public const string SessionUrl = "https://api.jmap.test/jmap/session";
    public const string ApiUrl = "https://api.jmap.test/jmap/api/";
    public const string BareHost = "jmap.test";

    public static readonly string[] ReadMethods = ["Mailbox/get", "Mailbox/changes", "Email/query", "Email/get", "Email/changes"];

    public List<FakeAccount> Accounts { get; } = [];

    public string? PrimaryMail { get; set; }

    public int MaxConcurrentRequests { get; set; } = 4;

    public int MaxCallsInRequest { get; set; } = 16;

    public int MaxObjectsInGet { get; set; } = 500;

    /// <summary>A cap the server puts on a query's page, whatever the limit asked.</summary>
    public int? QueryCap { get; set; }

    public bool AcceptRanges { get; set; } = true;

    public string SessionState { get; set; } = "s1";

    /// <summary>Where the session URL redirects (another site's, to test that the token does not follow); null for none.</summary>
    public string? SessionRedirect { get; set; }

    /// <summary>Statuses the next API requests answer with instead (429 with <see cref="RetryAfterSeconds"/>, 503, 401).</summary>
    public ConcurrentQueue<HttpStatusCode> NextStatuses { get; } = new();

    public int RetryAfterSeconds { get; set; }

    /// <summary>A request-level limit problem the next API request answers with (<c>maxCallsInRequest</c>).</summary>
    public string? NextLimitProblem { get; set; }

    public ConcurrentQueue<string> Requests { get; } = new();

    public ConcurrentQueue<string> Methods { get; } = new();

    /// <summary>Anything the client did past a limit, or a token sent where it should not have been.</summary>
    public ConcurrentQueue<string> Violations { get; } = new();

    public int MaxSeenConcurrent => _maxSeen;

    private int _inFlight;
    private int _maxSeen;

    public FakeAccount Account(string id) => Accounts.First(a => a.Id == id);

    public static JsonObject Mailbox(string id, string name, string? parentId = null, string? role = null, int sortOrder = 0)
        => new() { ["id"] = id, ["name"] = name, ["parentId"] = parentId, ["role"] = role, ["sortOrder"] = sortOrder, ["totalEmails"] = 0 };

    public void AddMailbox(string account, JsonObject mailbox)
    {
        var a = Account(account);
        a.Mailboxes[(string)mailbox["id"]!] = mailbox;
        a.Change("Mailbox", (string)mailbox["id"]!, 'c');
    }

    public void AddEmail(string account, FakeEmail email)
    {
        var a = Account(account);
        a.Emails[email.Id] = email;
        a.Change("Email", email.Id, 'c');
    }

    public void UpdateEmail(string account, string id, Action<FakeEmail> change)
    {
        var a = Account(account);
        change(a.Emails[id]);
        a.Change("Email", id, 'u');
    }

    public void DestroyEmail(string account, string id)
    {
        var a = Account(account);
        a.Emails.Remove(id);
        a.Change("Email", id, 'd');
    }

    /// <summary>The server forgets its history: changes since any state held are no longer calculable.</summary>
    public void ForgetHistory()
    {
        foreach (var a in Accounts)
        {
            a.HistoryFrom["Email"] = a.State["Email"];
            a.HistoryFrom["Mailbox"] = a.State["Mailbox"];
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Enqueue($"{request.Method} {uri.Host}{uri.PathAndQuery}");
        var auth = request.Headers.Authorization;
        if (auth is not null && uri.Scheme != Uri.UriSchemeHttps)
        {
            Violations.Enqueue($"token sent over http to {uri}");
        }

        if (auth is not null && !uri.Host.EndsWith("jmap.test", StringComparison.Ordinal))
        {
            Violations.Enqueue($"token sent to another site: {uri.Host}");
        }

        if (uri.Host == BareHost && uri.AbsolutePath == "/.well-known/jmap")
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            redirect.Headers.Location = new Uri(SessionUrl);
            return redirect;
        }

        if (auth is not { Scheme: "Bearer", Parameter: Token })
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        var now = Interlocked.Increment(ref _inFlight);
        int seen;
        while (now > (seen = _maxSeen) && Interlocked.CompareExchange(ref _maxSeen, now, seen) != seen)
        {
        }

        try
        {
            // a moment in flight, so that requests sent together are seen together
            await Task.Delay(1, cancellationToken);
            if (uri.AbsoluteUri == SessionUrl)
            {
                if (SessionRedirect is not null)
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri(SessionRedirect);
                    return redirect;
                }

                return Json(Session());
            }

            if (uri.AbsoluteUri == ApiUrl && request.Method == HttpMethod.Post)
            {
                if (NextStatuses.TryDequeue(out var status))
                {
                    var r = new HttpResponseMessage(status);
                    if (status == HttpStatusCode.TooManyRequests)
                    {
                        r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(RetryAfterSeconds));
                    }

                    return r;
                }

                return Api(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject());
            }

            if (uri.AbsolutePath.StartsWith("/jmap/download/", StringComparison.Ordinal))
            {
                return Download(uri, request.Headers.Range);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private JsonObject Session()
    {
        var accounts = new JsonObject();
        foreach (var a in Accounts)
        {
            accounts[a.Id] = new JsonObject
            {
                ["name"] = a.Name,
                ["isPersonal"] = a.IsPersonal,
                ["isReadOnly"] = a.IsReadOnly,
                ["accountCapabilities"] = new JsonObject { ["urn:ietf:params:jmap:core"] = new JsonObject(), ["urn:ietf:params:jmap:mail"] = new JsonObject() },
            };
        }

        return new JsonObject
        {
            ["capabilities"] = new JsonObject
            {
                ["urn:ietf:params:jmap:core"] = new JsonObject
                {
                    ["maxSizeUpload"] = 50_000_000,
                    ["maxConcurrentUpload"] = 4,
                    ["maxSizeRequest"] = 10_000_000,
                    ["maxConcurrentRequests"] = MaxConcurrentRequests,
                    ["maxCallsInRequest"] = MaxCallsInRequest,
                    ["maxObjectsInGet"] = MaxObjectsInGet,
                    ["maxObjectsInSet"] = 500,
                    ["collationAlgorithms"] = new JsonArray(),
                },
                ["urn:ietf:params:jmap:mail"] = new JsonObject(),
            },
            ["accounts"] = accounts,
            ["primaryAccounts"] = new JsonObject { ["urn:ietf:params:jmap:mail"] = PrimaryMail ?? Accounts.FirstOrDefault()?.Id },
            ["username"] = "tester@example.test",
            ["apiUrl"] = "/jmap/api/",
            ["downloadUrl"] = "/jmap/download/{accountId}/{blobId}/{name}?type={type}",
            ["uploadUrl"] = "/jmap/upload/{accountId}/",
            ["eventSourceUrl"] = "/jmap/eventsource/?types={types}&closeafter={closeafter}&ping={ping}",
            ["state"] = SessionState,
        };
    }

    private HttpResponseMessage Api(JsonObject request)
    {
        var calls = request["methodCalls"]!.AsArray();
        if (NextLimitProblem is { } limit)
        {
            NextLimitProblem = null;
            return Problem(limit);
        }

        if (calls.Count > MaxCallsInRequest)
        {
            Violations.Enqueue($"{calls.Count} calls in a request, past {MaxCallsInRequest}");
            return Problem("maxCallsInRequest");
        }

        var responses = new JsonArray();
        var done = new List<(string Name, string Id, JsonObject Args)>();
        foreach (var call in calls)
        {
            var name = (string)call![0]!;
            var args = call[1]!.AsObject();
            var id = (string)call[2]!;
            Methods.Enqueue(name);
            JsonObject answer;
            string answerName = name;
            try
            {
                Resolve(args, done);
                answer = name switch
                {
                    "Mailbox/get" => MailboxGet(args),
                    "Mailbox/changes" => Changes(args, "Mailbox"),
                    "Email/get" => EmailGet(args),
                    "Email/changes" => Changes(args, "Email"),
                    "Email/query" => EmailQuery(args),
                    _ => throw new MethodError("unknownMethod"),
                };
            }
            catch (MethodError e)
            {
                answerName = "error";
                answer = new JsonObject { ["type"] = e.Type };
            }

            done.Add((answerName, id, answer));
            responses.Add(new JsonArray(answerName, answer.DeepClone(), id));
        }

        return Json(new JsonObject { ["methodResponses"] = responses, ["sessionState"] = SessionState });
    }

    private static void Resolve(JsonObject args, List<(string Name, string Id, JsonObject Args)> done)
    {
        foreach (var key in args.Select(p => p.Key).Where(k => k.StartsWith('#')).ToList())
        {
            var r = args[key]!.AsObject();
            var source = done.FirstOrDefault(d => d.Id == (string)r["resultOf"]! && d.Name == (string)r["name"]!);
            if (source.Args is null)
            {
                throw new MethodError("invalidResultReference");
            }

            var path = ((string)r["path"]!).TrimStart('/');
            args.Remove(key);
            args[key[1..]] = source.Args[path]?.DeepClone() ?? throw new MethodError("invalidResultReference");
        }
    }

    private FakeAccount AccountOf(JsonObject args)
        => Accounts.FirstOrDefault(a => a.Id == (string?)args["accountId"]) ?? throw new MethodError("accountNotFound");

    private List<string>? Ids(JsonObject args)
    {
        if (args["ids"] is not JsonArray ids)
        {
            return null;
        }

        if (ids.Count > MaxObjectsInGet)
        {
            Violations.Enqueue($"{ids.Count} ids in a get, past {MaxObjectsInGet}");
            throw new MethodError("requestTooLarge");
        }

        return ids.Select(i => (string)i!).ToList();
    }

    private JsonObject MailboxGet(JsonObject args)
    {
        var a = AccountOf(args);
        var ids = Ids(args);
        var list = new JsonArray();
        var notFound = new JsonArray();
        foreach (var id in ids ?? [.. a.Mailboxes.Keys])
        {
            if (a.Mailboxes.TryGetValue(id, out var m))
            {
                list.Add(m.DeepClone());
            }
            else
            {
                notFound.Add(id);
            }
        }

        return new JsonObject { ["accountId"] = a.Id, ["state"] = a.State["Mailbox"].ToString(CultureInfo.InvariantCulture), ["list"] = list, ["notFound"] = notFound };
    }

    private JsonObject EmailGet(JsonObject args)
    {
        var a = AccountOf(args);
        var ids = Ids(args) ?? throw new MethodError("requestTooLarge");
        var fetchHtml = (bool?)args["fetchHTMLBodyValues"] == true;
        var max = (int?)args["maxBodyValueBytes"] ?? 0;
        var list = new JsonArray();
        var notFound = new JsonArray();
        foreach (var id in ids)
        {
            if (a.Emails.TryGetValue(id, out var e))
            {
                list.Add(Email(e, fetchHtml, max));
            }
            else
            {
                notFound.Add(id);
            }
        }

        return new JsonObject { ["accountId"] = a.Id, ["state"] = a.State["Email"].ToString(CultureInfo.InvariantCulture), ["list"] = list, ["notFound"] = notFound };
    }

    private static JsonArray Addresses(IEnumerable<(string? Name, string Email)> list)
        => new([.. list.Select(x => (JsonNode)new JsonObject { ["name"] = x.Name, ["email"] = x.Email })]);

    private static JsonObject Email(FakeEmail e, bool fetchHtml, int max)
    {
        var html = e.Html is null ? null : new JsonObject { ["partId"] = "1", ["blobId"] = e.BlobId + "-1", ["size"] = Encoding.UTF8.GetByteCount(e.Html), ["type"] = "text/html", ["charset"] = "utf-8" };
        var text = e.Text is null ? null : new JsonObject { ["partId"] = "2", ["blobId"] = e.BlobId + "-2", ["size"] = Encoding.UTF8.GetByteCount(e.Text), ["type"] = "text/plain", ["charset"] = "utf-8" };
        var htmlBody = new JsonArray();
        var textBody = new JsonArray();
        if ((html ?? text) is { } h)
        {
            htmlBody.Add(h.DeepClone());
        }

        if ((text ?? html) is { } t)
        {
            textBody.Add(t.DeepClone());
        }

        var attachments = new JsonArray();
        var n = 0;
        foreach (var a in e.Attachments)
        {
            attachments.Add(new JsonObject
            {
                ["partId"] = "a" + (++n).ToString(CultureInfo.InvariantCulture),
                ["blobId"] = a.BlobId,
                ["size"] = a.Bytes.Length,
                ["name"] = a.Name,
                ["type"] = a.Type,
                ["cid"] = a.Cid,
                ["disposition"] = a.Cid is null ? "attachment" : "inline",
            });
        }

        var keywords = new JsonObject();
        foreach (var k in e.Keywords)
        {
            keywords[k] = true;
        }

        var mailboxes = new JsonObject();
        foreach (var m in e.MailboxIds)
        {
            mailboxes[m] = true;
        }

        var o = new JsonObject
        {
            ["id"] = e.Id,
            ["blobId"] = e.BlobId,
            ["threadId"] = "T" + e.Id,
            ["mailboxIds"] = mailboxes,
            ["keywords"] = keywords,
            ["size"] = e.Raw.Length,
            ["receivedAt"] = e.ReceivedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["sentAt"] = e.SentAt?.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
            ["from"] = e.From is { } f ? Addresses([f]) : null,
            ["to"] = Addresses(e.To),
            ["cc"] = Addresses(e.Cc),
            ["bcc"] = Addresses(e.Bcc),
            ["subject"] = e.Subject,
            ["hasAttachment"] = e.Attachments.Count > 0,
            ["header:Importance:asText"] = e.Importance,
            ["header:X-Priority:asText"] = null,
            ["htmlBody"] = htmlBody,
            ["textBody"] = textBody,
            ["attachments"] = attachments,
        };
        if (fetchHtml)
        {
            var values = new JsonObject();
            foreach (var part in htmlBody)
            {
                var id = (string)part!["partId"]!;
                var value = id == "1" ? e.Html! : e.Text!;
                var truncated = e.TruncateBody || (max > 0 && value.Length > max);
                values[id] = new JsonObject { ["value"] = max > 0 && value.Length > max ? value[..max] : value, ["isTruncated"] = truncated, ["isEncodingProblem"] = false };
            }

            o["bodyValues"] = values;
        }

        return o;
    }

    private JsonObject EmailQuery(JsonObject args)
    {
        var a = AccountOf(args);
        var position = (int?)args["position"] ?? 0;
        var limit = (int?)args["limit"] ?? int.MaxValue;
        if (QueryCap is { } cap)
        {
            limit = Math.Min(limit, cap);
        }

        var all = a.Emails.Values.OrderByDescending(e => e.ReceivedAt).ThenBy(e => e.Id, StringComparer.Ordinal).Select(e => e.Id).ToList();
        var ids = new JsonArray([.. all.Skip(position).Take(limit).Select(i => (JsonNode)i)]);
        var answer = new JsonObject { ["accountId"] = a.Id, ["queryState"] = "q" + a.State["Email"].ToString(CultureInfo.InvariantCulture), ["canCalculateChanges"] = false, ["position"] = position, ["ids"] = ids };
        if ((bool?)args["calculateTotal"] == true)
        {
            answer["total"] = all.Count;
        }

        return answer;
    }

    /// <summary>
    /// The changes since a state (RFC 8620 5.2): from the log, at most maxChanges of them, each id told once (created where
    /// it was created in the window, destroyed where it went, else updated; created and gone within it, not at all).
    /// </summary>
    private JsonObject Changes(JsonObject args, string type)
    {
        var a = AccountOf(args);
        if (!int.TryParse((string?)args["sinceState"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var since) || since < a.HistoryFrom[type] || since > a.State[type])
        {
            throw new MethodError("cannotCalculateChanges");
        }

        var max = (int?)args["maxChanges"] ?? int.MaxValue;
        var window = a.Log.Where(l => l.Type == type && l.State > since).ToList();
        var more = window.Count > max;
        if (more)
        {
            window = window.Take(max).ToList();
        }

        var newState = window.Count == 0 ? since : window[^1].State;
        var created = new JsonArray();
        var updated = new JsonArray();
        var destroyed = new JsonArray();
        foreach (var group in window.GroupBy(l => l.Id))
        {
            var kinds = group.Select(g => g.Kind).ToList();
            var wasCreated = kinds.Contains('c');
            var gone = kinds[^1] == 'd';
            if (wasCreated && gone)
            {
                continue;
            }

            (gone ? destroyed : wasCreated ? created : updated).Add(group.Key);
        }

        return new JsonObject
        {
            ["accountId"] = a.Id,
            ["oldState"] = since.ToString(CultureInfo.InvariantCulture),
            ["newState"] = newState.ToString(CultureInfo.InvariantCulture),
            ["hasMoreChanges"] = more,
            ["created"] = created,
            ["updated"] = updated,
            ["destroyed"] = destroyed,
            ["updatedProperties"] = null,
        };
    }

    private HttpResponseMessage Download(Uri uri, RangeHeaderValue? range)
    {
        var parts = uri.AbsolutePath["/jmap/download/".Length..].Split('/');
        var account = Accounts.FirstOrDefault(a => a.Id == Uri.UnescapeDataString(parts[0]));
        var blobId = Uri.UnescapeDataString(parts[1]);
        var bytes = account?.Emails.Values.Select(e => e.BlobId == blobId ? e.Raw : e.Attachments.FirstOrDefault(x => x.BlobId == blobId)?.Bytes).FirstOrDefault(b => b is not null);
        if (bytes is null)
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (AcceptRanges && range?.Ranges.FirstOrDefault() is { From: { } from })
        {
            var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes, (int)from, bytes.Length - (int)from) };
            partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, bytes.Length - 1, bytes.Length);
            return partial;
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    }

    private static HttpResponseMessage Problem(string limit)
    {
        var body = new JsonObject { ["type"] = "urn:ietf:params:jmap:error:limit", ["limit"] = limit, ["status"] = 400, ["detail"] = "past the limit" };
        return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/problem+json") };
    }

    private static HttpResponseMessage Json(JsonObject body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private sealed class MethodError(string type) : Exception("method error")
    {
        public string Type => type;
    }
}
