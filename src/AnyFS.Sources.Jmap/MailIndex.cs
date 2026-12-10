using System.IO.Compression;
using System.Text.Json;

namespace AnyFS.Sources.Jmap;

/// <summary>
/// One account's part of the index (docs/spec.md 7.1): its mailboxes and every email's light properties, with the state
/// strings they are as of, so that a sync asks only for what changed since. Ids, names, subjects and dates only, never a
/// body. Changed by one sync at a time; read under its lock when the tree is built.
/// </summary>
internal sealed class AccountIndex(string accountId, string name)
{
    public object Gate { get; } = new();

    public string AccountId => accountId;

    public string Name { get; set; } = name;

    public string? MailboxState { get; set; }

    public string? EmailState { get; set; }

    public Dictionary<string, JMailbox> Mailboxes { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, JEmail> Emails { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether it has been read whole at least once (else it has nothing to sync from).</summary>
    public bool IsRead => MailboxState is not null && EmailState is not null;

    public AccountIndexData ToData()
    {
        lock (Gate)
        {
            return new AccountIndexData(AccountId, Name, MailboxState, EmailState, [.. Mailboxes.Values], [.. Emails.Values]);
        }
    }

    public static AccountIndex FromData(AccountIndexData data)
    {
        var index = new AccountIndex(data.AccountId, data.Name) { MailboxState = data.MailboxState, EmailState = data.EmailState };
        foreach (var m in data.Mailboxes)
        {
            index.Mailboxes[m.Id] = m;
        }

        foreach (var e in data.Emails)
        {
            index.Emails[e.Id] = e;
        }

        return index;
    }

    /// <summary>Takes another index's content whole (a full read replacing what was held).</summary>
    public void ReplaceWith(AccountIndex fresh)
    {
        lock (Gate)
        {
            MailboxState = fresh.MailboxState;
            EmailState = fresh.EmailState;
            Mailboxes.Clear();
            foreach (var (id, m) in fresh.Mailboxes)
            {
                Mailboxes[id] = m;
            }

            Emails.Clear();
            foreach (var (id, e) in fresh.Emails)
            {
                Emails[id] = e;
            }
        }
    }
}

/// <summary>What a sync found: whether anything shown changed, and the emails gone (whose kept listings and blobs go too).</summary>
internal sealed record SyncResult(bool Changed, IReadOnlyList<string> Destroyed);

/// <summary>
/// Reading an account (docs/spec.md 7.2, 7.3): whole, by Email/query pages each paired with an Email/get of their ids, as
/// many pairs a request as the server allows; and since a state, by Mailbox/changes and Email/changes with the created and
/// updated fetched in the same request by back-reference.
/// </summary>
internal static class MailSync
{
    /// <summary>The account read whole into a new index, from the states taken before its first page, caught up after the last.</summary>
    public static async Task<AccountIndex> ReadAllAsync(JmapClient client, JmapAccount account, Action<long, long?>? progress, CancellationToken ct)
    {
        var fresh = new AccountIndex(account.Id, account.Name);

        // the states first, so whatever moves while the pages are read is caught by the changes after
        var start = await client.CallAsync(
        [
            new JmapCall("Email/get", "s", w =>
            {
                w.WriteString("accountId", account.Id);
                w.Strings("ids", []);
            }),
            new JmapCall("Mailbox/get", "m", w =>
            {
                w.WriteString("accountId", account.Id);
                w.WriteNull("ids");
                w.Strings("properties", JMailbox.Properties.Split(','));
            }),
        ], ct).ConfigureAwait(false);
        var emailState = Json.Str(start.Get("s", "Email/get"), "state") ?? "";
        var mailboxes = start.Get("m", "Mailbox/get");
        foreach (var m in List(mailboxes))
        {
            if (JMailbox.From(m) is { } mailbox)
            {
                fresh.Mailboxes[mailbox.Id] = mailbox;
            }
        }

        fresh.MailboxState = Json.Str(mailboxes, "state") ?? "";

        long position = 0;
        long? total = null;
        int? cap = null;
        while (total is null || position < total)
        {
            var limits = client.Limits;
            var pageSize = Math.Min(cap ?? 1000, Math.Min(limits.MaxObjectsInGet, 1000));

            // the first request learns the total (and any cap the server puts on a page) from one pair; then as many as allowed
            var pairs = total is null ? 1 : Math.Max(1, Math.Min(limits.MaxCallsInRequest / 2, 8));
            var calls = new List<JmapCall>();
            var positions = new List<long>();
            for (var i = 0; i < pairs; i++)
            {
                var at = position + (i * (long)pageSize);
                if (total is not null && at >= total)
                {
                    break;
                }

                positions.Add(at);
                var q = "q" + JmapWrite.Number(i);
                var calculate = total is null;
                calls.Add(new JmapCall("Email/query", q, w =>
                {
                    w.WriteString("accountId", account.Id);
                    w.WriteStartArray("sort");
                    w.WriteStartObject();
                    w.WriteString("property", "receivedAt");
                    w.WriteBoolean("isAscending", false);
                    w.WriteEndObject();
                    w.WriteEndArray();
                    w.WriteBoolean("collapseThreads", false);
                    w.WriteNumber("position", at);
                    w.WriteNumber("limit", pageSize);
                    w.WriteBoolean("calculateTotal", calculate);
                }));
                calls.Add(new JmapCall("Email/get", "g" + JmapWrite.Number(i), w =>
                {
                    w.WriteString("accountId", account.Id);
                    w.Reference("ids", q, "Email/query", "/ids");
                    w.Strings("properties", JEmail.Properties);
                }));
            }

            if (calls.Count == 0)
            {
                break;
            }

            var answers = await client.CallAsync(calls, ct).ConfigureAwait(false);
            var ended = false;
            for (var i = 0; i < positions.Count; i++)
            {
                var query = answers.Get("q" + JmapWrite.Number(i), "Email/query");
                total ??= Json.Long(query, "total");
                var ids = Json.Strings(query, "ids").Count;
                foreach (var e in List(answers.Get("g" + JmapWrite.Number(i), "Email/get")))
                {
                    if (JEmail.From(e) is { } email)
                    {
                        fresh.Emails[email.Id] = email;
                    }
                }

                position = positions[i] + ids;
                if (ids == 0)
                {
                    ended = true;
                    break;
                }

                if (ids < pageSize)
                {
                    // a server that caps a page below what was asked: the pairs after this one were placed wrongly
                    if (total is null || position >= total)
                    {
                        ended = true;
                    }
                    else
                    {
                        cap = ids;
                    }

                    break;
                }
            }

            progress?.Invoke(fresh.Emails.Count, total);
            if (ended)
            {
                break;
            }
        }

        // caught up from before the first page: what came, went or moved meanwhile
        fresh.EmailState = emailState;
        await ChangesAsync(client, fresh, ct).ConfigureAwait(false);
        return fresh;
    }

    /// <summary>
    /// Brings <paramref name="index"/> up to its account's present state from the states it holds. Throws
    /// <see cref="JmapMethodException"/> <c>cannotCalculateChanges</c> where the server cannot say (read it whole then).
    /// </summary>
    public static async Task<SyncResult> ChangesAsync(JmapClient client, AccountIndex index, CancellationToken ct)
    {
        var changed = false;
        var destroyed = new List<string>();
        var pending = new List<string> { "Mailbox", "Email" };
        while (pending.Count > 0)
        {
            var limits = client.Limits;
            var maxChanges = Math.Min(limits.MaxObjectsInGet, 1000);
            var perRequest = Math.Max(1, limits.MaxCallsInRequest / 3);
            var next = new List<string>();
            foreach (var batch in pending.Chunk(perRequest))
            {
                var calls = new List<JmapCall>();
                foreach (var type in batch)
                {
                    string since;
                    lock (index.Gate)
                    {
                        since = (type == "Mailbox" ? index.MailboxState : index.EmailState) ?? "";
                    }

                    var properties = type == "Mailbox" ? JMailbox.Properties.Split(',') : JEmail.Properties;
                    calls.Add(new JmapCall($"{type}/changes", type + "c", w =>
                    {
                        w.WriteString("accountId", index.AccountId);
                        w.WriteString("sinceState", since);
                        w.WriteNumber("maxChanges", maxChanges);
                    }));
                    if (limits.MaxCallsInRequest >= 3)
                    {
                        foreach (var which in new[] { "created", "updated" })
                        {
                            calls.Add(new JmapCall($"{type}/get", type + which, w =>
                            {
                                w.WriteString("accountId", index.AccountId);
                                w.Reference("ids", type + "c", $"{type}/changes", "/" + which);
                                w.Strings("properties", properties);
                            }));
                        }
                    }
                }

                var answers = await client.CallAsync(calls, ct).ConfigureAwait(false);
                foreach (var type in batch)
                {
                    var changes = answers.Get(type + "c", $"{type}/changes");
                    var newState = Json.Str(changes, "newState") ?? "";
                    var gone = Json.Strings(changes, "destroyed");
                    List<JsonElement> found;
                    if (limits.MaxCallsInRequest >= 3)
                    {
                        found = [.. List(answers.Get(type + "created", $"{type}/get")), .. List(answers.Get(type + "updated", $"{type}/get"))];
                    }
                    else
                    {
                        var ids = Json.Strings(changes, "created").Concat(Json.Strings(changes, "updated")).ToList();
                        found = await GetAsync(client, index.AccountId, type, ids, type == "Mailbox" ? JMailbox.Properties.Split(',') : JEmail.Properties, ct).ConfigureAwait(false);
                    }

                    lock (index.Gate)
                    {
                        if (type == "Mailbox")
                        {
                            foreach (var e in found)
                            {
                                if (JMailbox.From(e) is { } m && (!index.Mailboxes.TryGetValue(m.Id, out var held) || held != m))
                                {
                                    index.Mailboxes[m.Id] = m;
                                    changed = true;
                                }
                            }

                            foreach (var id in gone)
                            {
                                changed |= index.Mailboxes.Remove(id);
                            }

                            index.MailboxState = newState;
                        }
                        else
                        {
                            foreach (var e in found)
                            {
                                if (JEmail.From(e) is { } m && (!index.Emails.TryGetValue(m.Id, out var held) || !held.SameAs(m)))
                                {
                                    index.Emails[m.Id] = m;
                                    changed = true;
                                }
                            }

                            foreach (var id in gone)
                            {
                                if (index.Emails.Remove(id))
                                {
                                    changed = true;
                                    destroyed.Add(id);
                                }
                            }

                            index.EmailState = newState;
                        }
                    }

                    if (Json.Bool(changes, "hasMoreChanges") == true)
                    {
                        next.Add(type);
                    }
                }
            }

            pending = next;
        }

        return new SyncResult(changed, destroyed);
    }

    /// <summary>Objects by id, as many gets a request and ids a get as the server allows.</summary>
    public static async Task<List<JsonElement>> GetAsync(JmapClient client, string accountId, string type, IReadOnlyList<string> ids, IReadOnlyList<string> properties, CancellationToken ct, Action<Utf8JsonWriter>? more = null)
    {
        var found = new List<JsonElement>();
        var limits = client.Limits;
        var chunks = ids.Distinct(StringComparer.Ordinal).Chunk(Math.Max(1, limits.MaxObjectsInGet)).ToList();
        foreach (var request in chunks.Chunk(Math.Max(1, limits.MaxCallsInRequest)))
        {
            var calls = request.Select((chunk, i) => new JmapCall($"{type}/get", "g" + JmapWrite.Number(i), w =>
            {
                w.WriteString("accountId", accountId);
                w.Strings("ids", chunk);
                w.Strings("properties", properties);
                more?.Invoke(w);
            })).ToList();
            var answers = await client.CallAsync(calls, ct).ConfigureAwait(false);
            for (var i = 0; i < calls.Count; i++)
            {
                found.AddRange(List(answers.Get("g" + JmapWrite.Number(i), $"{type}/get")));
            }
        }

        return found;
    }

    private static IEnumerable<JsonElement> List(JsonElement answer)
        => answer.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];
}

/// <summary>An account's index as saved.</summary>
internal sealed record AccountIndexData(string AccountId, string Name, string? MailboxState, string? EmailState, List<JMailbox> Mailboxes, List<JEmail> Emails);

/// <summary>The index file (docs/spec.md 7.1): whose it is (the session's address and the settings that shape the tree) and each account's part.</summary>
internal sealed record MailIndexData(int Version, string Session, string Shape, List<AccountIndexData> Accounts);

/// <summary>An attachment as its message's listing keeps it: name and length, and the blob it is read from, so that it opens without the message being read again.</summary>
internal sealed record ListedFile(string Name, long Length, string? BlobId = null, string? Type = null);

/// <summary>What a message's folder lists besides message.eml (whose length the index has): message.md's length and the attachments'.</summary>
internal sealed record ItemListing(long MarkdownLength, List<ListedFile> Attachments);

/// <summary>Every message's listing as last made, by "accountId/emailId": an email never changes, so neither does its listing.</summary>
internal sealed record ItemListingsData(int Version, string Session, Dictionary<string, ItemListing> Items);

/// <summary>
/// Saving and loading the kept files: gzipped JSON, written beside and moved over (a crash leaves the old file whole). Written
/// with Utf8JsonWriter and read with JsonDocument by hand: the serializer's generated code reaches System.Text.Encodings.Web,
/// which the trimmed host does not carry (anyfs plugin check). A file that cannot be read is no file: the source reads afresh.
/// </summary>
internal static class KeptFile
{
    public const int Version = 1;
    public const string IndexName = "mail-index.json.gz";
    public const string ListingsName = "item-listings.json.gz";

    public static void SaveIndex(string path, MailIndexData data) => Write(path, w =>
    {
        w.WriteNumber("version", data.Version);
        w.WriteString("session", data.Session);
        w.WriteString("shape", data.Shape);
        w.WriteStartArray("accounts");
        foreach (var a in data.Accounts)
        {
            w.WriteStartObject();
            w.WriteString("accountId", a.AccountId);
            w.WriteString("name", a.Name);
            w.WriteString("mailboxState", a.MailboxState);
            w.WriteString("emailState", a.EmailState);
            w.WriteStartArray("mailboxes");
            foreach (var m in a.Mailboxes)
            {
                w.WriteStartObject();
                w.WriteString("id", m.Id);
                w.WriteString("name", m.Name);
                w.WriteString("parentId", m.ParentId);
                w.WriteString("role", m.Role);
                w.WriteNumber("sortOrder", m.SortOrder);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteStartArray("emails");
            foreach (var e in a.Emails)
            {
                w.WriteStartObject();
                w.WriteString("id", e.Id);
                w.WriteString("blobId", e.BlobId);
                w.Strings("mailboxIds", e.MailboxIds);
                w.WriteString("receivedAt", e.ReceivedAt);
                if (e.SentAt is { } sent)
                {
                    w.WriteString("sentAt", sent);
                }

                w.WriteNumber("size", e.Size);
                w.WriteString("fromName", e.FromName);
                w.WriteString("fromEmail", e.FromEmail);
                w.WriteString("subject", e.Subject);
                w.WriteBoolean("hasAttachment", e.HasAttachment);
                w.WriteBoolean("draft", e.Draft);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();
    });

    public static MailIndexData? LoadIndex(string path) => Read(path, root =>
    {
        var accounts = new List<AccountIndexData>();
        foreach (var a in Items(root, "accounts"))
        {
            var mailboxes = Items(a, "mailboxes").Select(JMailbox.From).OfType<JMailbox>().ToList();
            var emails = new List<JEmail>();
            foreach (var e in Items(a, "emails"))
            {
                if (Json.Str(e, "id") is { } id && Json.Str(e, "blobId") is { } blob && Json.Date(e, "receivedAt") is { } received)
                {
                    emails.Add(new JEmail(id, blob, [.. Json.Strings(e, "mailboxIds")], received, Json.Date(e, "sentAt"), Json.Long(e, "size") ?? 0,
                        Json.Str(e, "fromName"), Json.Str(e, "fromEmail"), Json.Str(e, "subject"), Json.Bool(e, "hasAttachment") ?? false, Json.Bool(e, "draft") ?? false));
                }
            }

            if (Json.Str(a, "accountId") is { } accountId)
            {
                accounts.Add(new AccountIndexData(accountId, Json.Str(a, "name") ?? accountId, Json.Str(a, "mailboxState"), Json.Str(a, "emailState"), mailboxes, emails));
            }
        }

        return new MailIndexData((int)(Json.Long(root, "version") ?? 0), Json.Str(root, "session") ?? "", Json.Str(root, "shape") ?? "", accounts);
    });

    public static void SaveListings(string path, ItemListingsData data) => Write(path, w =>
    {
        w.WriteNumber("version", data.Version);
        w.WriteString("session", data.Session);
        w.WriteStartObject("items");
        foreach (var (key, listing) in data.Items)
        {
            w.WriteStartObject(key);
            w.WriteNumber("md", listing.MarkdownLength);
            w.WriteStartArray("attachments");
            foreach (var f in listing.Attachments)
            {
                w.WriteStartObject();
                w.WriteString("name", f.Name);
                w.WriteNumber("length", f.Length);
                w.WriteString("blobId", f.BlobId);
                w.WriteString("type", f.Type);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndObject();
    });

    public static ItemListingsData? LoadListings(string path) => Read(path, root =>
    {
        var items = new Dictionary<string, ItemListing>(StringComparer.Ordinal);
        if (root.TryGetProperty("items", out var all) && all.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in all.EnumerateObject())
            {
                var attachments = Items(item.Value, "attachments")
                    .Where(f => Json.Str(f, "name") is not null)
                    .Select(f => new ListedFile(Json.Str(f, "name")!, Json.Long(f, "length") ?? 0, Json.Str(f, "blobId"), Json.Str(f, "type")))
                    .ToList();
                items[item.Name] = new ItemListing(Json.Long(item.Value, "md") ?? 0, attachments);
            }
        }

        return new ItemListingsData((int)(Json.Long(root, "version") ?? 0), Json.Str(root, "session") ?? "", items);
    });

    private static void Write(string path, Action<Utf8JsonWriter> body)
    {
        var temp = path + ".tmp";
        using (var file = File.Create(temp))
        using (var zip = new GZipStream(file, CompressionLevel.Fastest))
        using (var w = new Utf8JsonWriter(zip))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }

        File.Move(temp, path, overwrite: true);
    }

    private static T? Read<T>(string path, Func<JsonElement, T> read)
        where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var file = File.OpenRead(path);
            using var zip = new GZipStream(file, CompressionMode.Decompress);
            using var doc = JsonDocument.Parse(zip);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? read(doc.RootElement) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement e, string name)
        => e.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];
}
