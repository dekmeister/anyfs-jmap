using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AnyFS.Sdk;
using Microsoft.Extensions.Logging;

namespace AnyFS.Sources.Jmap;

/// <summary>
/// A JMAP server's mail (type <c>jmap</c>), read-only, in the Outlook source's mail layout (docs/spec.md):
/// <code>
/// Inbox/2026/10/2026-10-24 105729 - Adele Vance - Quarterly figures/
///   message.md  message.eml  attachments/figures.xlsx
/// </code>
/// The tree is built from an index of every email's light properties, kept between starts, and brought up to date with
/// Email/changes and Mailbox/changes (a full read where the server cannot say). A message's folder is listed when opened:
/// the email is read (opens close together share one request), its Markdown made, and its listing kept for good, since an
/// email never changes. Blobs are read when opened: ranged where the server takes ranges, else spooled.
/// </summary>
public sealed class JmapSource : SourceBase, ICountable
{
    private const string MessageMarkdownName = MailNames.MessageMarkdown;
    private const string MessageMimeName = MailNames.MessageMime;
    private const int SmallFile = 1 << 20;
    private const int MadeKept = 200;
    private const int BodyValueBytes = 4 << 20;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(30);

    private readonly JmapSettings _settings;
    private readonly Func<HttpMessageHandler>? _handler;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly SemaphoreSlim _syncing = new(1, 1);
    private readonly ConcurrentDictionary<string, ItemListing> _listings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<MessageFiles>> _made = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _madeOrder = new();
    private readonly object _batchGate = new();
    private Dictionary<(string Account, string Id), TaskCompletionSource<JsonElement>> _batch = [];
    private JmapClient? _client;
    private SpoolCache? _spool;
    private IReadOnlyList<JmapAccount> _accounts = [];
    private List<AccountIndex> _indexes = [];
    private volatile MailTree? _tree;
    private volatile Task? _firstRead;
    private volatile string? _lastFailure;
    private Task? _loop;
    private bool? _ranges;
    private int _listingsDirty;
    private string? _savedStates;
    private DateTimeOffset _savedAt;

    public JmapSource(JmapSettings settings)
        : this(settings, handler: null)
    {
    }

    /// <summary>For tests: the requests go through <paramref name="handler"/>'s handlers rather than the network.</summary>
    internal JmapSource(JmapSettings settings, Func<HttpMessageHandler>? handler)
    {
        _settings = settings;
        _handler = handler;
    }

    public override SourceCapabilities Capabilities => new(CanWrite: false, CaseInsensitive: true);

    // health follows the syncs as they end and the reads as they go, not the calls answered from the tree, which ask nothing
    protected override bool HealthFollowsCalls => false;

    /// <summary>For tests: a sync now, as the timer would start one, waited for.</summary>
    internal Task SyncNowAsync(CancellationToken ct) => SyncAsync(ct);

    /// <summary>For tests: the tree being served, null before the first read is in.</summary>
    internal MailTree? Tree => _tree;

    /// <summary>For tests: whether downloads are ranged (null before the first large one).</summary>
    internal bool? Ranges => _ranges;

    private JmapClient Client => _client ?? throw VfsException.Unavailable("the JMAP source has not been opened yet");

    private string Host => _settings.SessionUrl?.Host ?? "the server";

    protected override async Task OnInitialiseAsync(CancellationToken ct)
    {
        var url = _settings.SessionUrl ?? throw new SourceFailedException("The server is not an http or https address.", permanent: true);
        if (string.IsNullOrWhiteSpace(_settings.Token))
        {
            throw new SourceFailedException("No API token is set (see the README: a read-only mail token).", permanent: true);
        }

        _client = new JmapClient(_settings.Token, _handler?.Invoke() ?? JmapClient.CreateHandler(_settings.TrustAnyCertificate, Context.UpstreamWatcher), _settings.Concurrency);
        Context.ReportProgress($"Reading the JMAP session at {url.Host}");
        JmapSession session;
        try
        {
            session = await _client.DiscoverAsync(url, _settings.IsBareHost, ct).ConfigureAwait(false);
        }
        catch (JmapAuthException ex)
        {
            throw new SourceFailedException(ex.Message, permanent: true, ex);
        }
        catch (JmapHttpException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            throw new SourceFailedException($"{ex.Message}: no JMAP session there, or the token may not read it.", permanent: true, ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or JmapHttpException)
        {
            throw new SourceFailedException($"Could not reach {url.Host}: {ex.Message}", permanent: false, ex);
        }

        var (accounts, problem) = AccountChoice.Select(session, _settings.AccountNames);
        if (problem is not null)
        {
            throw new SourceFailedException(problem, permanent: true);
        }

        _accounts = accounts;
        _spool = new SpoolCache(Path.Combine(Context.CacheDirectory, "spool"), logger: Logger);
        LoadKept(session);
        if (_indexes.All(i => i.IsRead))
        {
            Swap();
        }

        Logger.LogInformation("jmap: serving {Count} account(s) from {Host} ({Limits})", _accounts.Count, session.ApiUrl.Host, session.Limits);

        // the first sync now: from what was kept, only what changed; else every account read whole, which the first
        // listing waits for
        _firstRead = SyncAsync(_stopping.Token);
        _loop = Task.Run(() => LoopAsync(_stopping.Token));
    }

    public override async IAsyncEnumerable<VfsEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        path = VfsPath.Normalize(path);
        var (node, inside) = await ResolveAsync(path, ct).ConfigureAwait(false);
        switch (node)
        {
            case DirNode dir when inside.Count == 0:
                foreach (var child in dir.Children)
                {
                    yield return child.Entry;
                }

                yield break;
            case MessageNode message when inside.Count == 0:
                foreach (var entry in await MessageEntriesAsync(message, ct).ConfigureAwait(false))
                {
                    yield return entry;
                }

                yield break;
            case MessageNode message when inside is [var name] && name.Equals(MailNames.AttachmentsFolder, StringComparison.OrdinalIgnoreCase):
                var listing = await ListingAsync(message, ct).ConfigureAwait(false);
                if (listing.Attachments.Count == 0)
                {
                    throw VfsException.NotFound(path);
                }

                foreach (var a in listing.Attachments)
                {
                    yield return VfsEntry.File(a.Name, a.Length, message.Email.ReceivedAt, message.Email.ReceivedAt);
                }

                yield break;
        }

        throw await StatAsync(path, ct).ConfigureAwait(false) is null ? VfsException.NotFound(path) : VfsException.NotADirectory(path);
    }

    public override async Task<VfsEntry?> StatAsync(string path, CancellationToken ct)
    {
        path = VfsPath.Normalize(path);
        if (path.Length == 0)
        {
            return VfsEntry.Directory("");
        }

        try
        {
            var (node, inside) = await ResolveAsync(path, ct).ConfigureAwait(false);
            if (inside.Count == 0)
            {
                return node.Entry;
            }

            if (node is not MessageNode message || inside.Count > 2)
            {
                return null;
            }

            var entries = await MessageEntriesAsync(message, ct).ConfigureAwait(false);
            var first = entries.FirstOrDefault(e => e.Name.Equals(inside[0], StringComparison.OrdinalIgnoreCase));
            if (first is null || inside.Count == 1)
            {
                return first;
            }

            if (!first.IsDirectory)
            {
                return null;
            }

            var a = (await ListingAsync(message, ct).ConfigureAwait(false)).Attachments.FirstOrDefault(f => f.Name.Equals(inside[1], StringComparison.OrdinalIgnoreCase));
            return a is null ? null : VfsEntry.File(a.Name, a.Length, message.Email.ReceivedAt, message.Email.ReceivedAt);
        }
        catch (VfsException ex) when (ex.Error is VfsError.NotFound or VfsError.NotADirectory)
        {
            return null;
        }
    }

    public override async Task<IVfsFile> OpenAsync(string path, VfsOpenMode mode, CancellationToken ct)
    {
        path = VfsPath.Normalize(path);
        if (mode.IsWrite())
        {
            throw VfsException.NotSupported("writing to a JMAP source");
        }

        var (node, inside) = await ResolveAsync(path, ct).ConfigureAwait(false);
        if (node is not MessageNode message || inside.Count == 0)
        {
            throw node is MessageNode or DirNode ? VfsException.IsADirectory(path) : VfsException.NotFound(path);
        }

        if (inside is [var file])
        {
            if (file.Equals(MessageMarkdownName, StringComparison.OrdinalIgnoreCase))
            {
                return new BytesVfsFile((await MessageFilesAsync(message, ct).ConfigureAwait(false)).Markdown);
            }

            if (file.Equals(MessageMimeName, StringComparison.OrdinalIgnoreCase))
            {
                return await OpenBlobAsync(message.AccountId, message.Email.BlobId, "message/rfc822", MessageMimeName, message.Email.Size, ct).ConfigureAwait(false);
            }

            if (file.Equals(MailNames.AttachmentsFolder, StringComparison.OrdinalIgnoreCase) && (await ListingAsync(message, ct).ConfigureAwait(false)).Attachments.Count > 0)
            {
                throw VfsException.IsADirectory(path);
            }
        }
        else if (inside is [var folder, var name] && folder.Equals(MailNames.AttachmentsFolder, StringComparison.OrdinalIgnoreCase))
        {
            var listing = await ListingAsync(message, ct).ConfigureAwait(false);
            if (listing.Attachments.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } a)
            {
                var blob = a.BlobId;
                var type = a.Type;
                if (blob is null)
                {
                    // a listing kept by an earlier version without the blob: the message is read again for it
                    var part = (await MessageFilesAsync(message, ct).ConfigureAwait(false)).Attachments.First(x => x.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase)).Part;
                    blob = part.BlobId!;
                    type = part.Type;
                }

                return await OpenBlobAsync(message.AccountId, blob, type ?? "application/octet-stream", a.Name, a.Length, ct).ConfigureAwait(false);
            }
        }

        throw VfsException.NotFound(path);
    }

    /// <summary>
    /// Reads every message whose folder has not yet been listed (fifty a get, as many gets a request as the server allows), so
    /// that the count is the whole tree's, attachments and all; each listing is kept, so their folders then open at once.
    /// </summary>
    public async Task CountFilesAsync(CancellationToken ct)
    {
        await TreeAsync(ct).ConfigureAwait(false);
        var tree = _tree!;
        var missing = tree.Messages().Where(m => !_listings.ContainsKey(m.Key)).DistinctBy(m => m.Key).ToList();
        if (missing.Count > 0)
        {
            Counters.SetState(EnumerationState.InProgress);
            var done = 0;
            var batches = missing.GroupBy(m => m.AccountId).SelectMany(g => g.Chunk(50).Select(c => (Account: g.Key, Messages: c))).ToList();
            await Bounded.ForEachAsync(batches, Math.Max(1, Math.Min(_settings.Concurrency, Client.Limits.MaxConcurrentRequests)), ct, async (batch, t) =>
            {
                var found = await FetchAsync(batch.Account, [.. batch.Messages.Select(m => m.Email.Id)], t).ConfigureAwait(false);
                foreach (var m in batch.Messages)
                {
                    if (found.TryGetValue(m.Email.Id, out var e) && JEmailFull.Parse(e) is { } full)
                    {
                        Keep(m.Key, MessageFiles.Build(full).Listing);
                    }
                }

                var now = Interlocked.Add(ref done, batch.Messages.Length);
                Context.ReportProgress($"Counting files: {now:N0} of {missing.Count:N0} messages", (double)now / missing.Count);
            }).ConfigureAwait(false);
        }

        Recount();
        SaveListings();
    }

    public override async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        try
        {
            if (_client is not null)
            {
                SaveIndex(force: true);
                SaveListings();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogWarning(ex, "jmap: the kept index could not be saved");
        }

        if (_spool is not null)
        {
            await _spool.DisposeAsync().ConfigureAwait(false);
        }

        _client?.Dispose();
        _stopping.Dispose();
        _wake.Dispose();
        _syncing.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    // ---- the tree ----

    private async Task<MailTree> TreeAsync(CancellationToken ct)
    {
        if (_tree is { } tree)
        {
            return tree;
        }

        if (_firstRead is { IsCompleted: false } reading)
        {
            try
            {
                await reading.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw VfsException.Unavailable($"{Host}: {Said(ex)}");
            }
        }

        return _tree ?? throw VfsException.Unavailable($"{Host}: {_lastFailure ?? "the mail is still being read"}");
    }

    private async Task<(TreeNode Node, IReadOnlyList<string> Inside)> ResolveAsync(string path, CancellationToken ct)
    {
        var tree = await TreeAsync(ct).ConfigureAwait(false);
        var found = tree.Resolve(path) ?? throw VfsException.NotFound(path);
        if (found.Inside.Count > 0 && found.Node is not MessageNode)
        {
            throw VfsException.NotADirectory(path);
        }

        return (found.Node, found.Inside);
    }

    private void Swap()
    {
        _tree = MailTree.Build(_indexes, _settings.PerAccount, _settings.ShowEmpty);
        Recount();
    }

    /// <summary>The count from the tree and the listings kept: Complete once every message's folder has been listed.</summary>
    private void Recount()
    {
        if (_tree is not { } tree)
        {
            return;
        }

        long files = 0, folders = tree.FolderCount;
        var all = true;
        foreach (var m in tree.Messages())
        {
            files += 2;
            if (_listings.TryGetValue(m.Key, out var listing))
            {
                files += listing.Attachments.Count;
                folders += listing.Attachments.Count > 0 ? 1 : 0;
            }
            else
            {
                all = false;
                folders += m.Email.HasAttachment ? 1 : 0;
            }
        }

        Counters.Set(files, folders, all ? EnumerationState.Complete : EnumerationState.Unknown);
    }

    // ---- a message's folder ----

    private async Task<IReadOnlyList<VfsEntry>> MessageEntriesAsync(MessageNode message, CancellationToken ct)
    {
        var listing = await ListingAsync(message, ct).ConfigureAwait(false);
        var when = message.Email.ReceivedAt;
        var entries = new List<VfsEntry>(3)
        {
            VfsEntry.File(MessageMarkdownName, listing.MarkdownLength, when, when),
            VfsEntry.File(MessageMimeName, message.Email.Size, when, when),
        };
        if (listing.Attachments.Count > 0)
        {
            entries.Add(VfsEntry.Directory(MailNames.AttachmentsFolder, when, when));
        }

        return entries;
    }

    private async Task<ItemListing> ListingAsync(MessageNode message, CancellationToken ct)
        => _listings.TryGetValue(message.Key, out var kept) ? kept : (await MessageFilesAsync(message, ct).ConfigureAwait(false)).Listing;

    /// <summary>The message's files, made from the email read now (or of late: the last few hundred are kept); its listing kept with them.</summary>
    private async Task<MessageFiles> MessageFilesAsync(MessageNode message, CancellationToken ct)
    {
        var made = _made.GetOrAdd(message.Key, _ => MakeAsync(message));
        try
        {
            return await made.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (made.IsFaulted || made.IsCanceled)
        {
            // a failure is not kept: the next open tries again
            _made.TryRemove(new KeyValuePair<string, Task<MessageFiles>>(message.Key, made));
            throw;
        }
    }

    private async Task<MessageFiles> MakeAsync(MessageNode message)
    {
        await Task.Yield();
        JsonElement found;
        try
        {
            found = await FetchOneAsync(message.AccountId, message.Email.Id).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JmapAuthException or JmapHttpException or JmapMethodException or JmapRequestException or HttpRequestException)
        {
            throw ex is JmapAuthException ? new VfsException(VfsError.AccessDenied, ex.Message) : VfsException.Unavailable($"{Host}: {ex.Message}");
        }

        var files = MessageFiles.Build(JEmailFull.Parse(found) ?? throw VfsException.Unavailable($"{Host}: the message's answer could not be read"));
        Keep(message.Key, files.Listing);
        _madeOrder.Enqueue(message.Key);
        while (_madeOrder.Count > MadeKept && _madeOrder.TryDequeue(out var old))
        {
            if (old != message.Key)
            {
                _made.TryRemove(old, out _);
            }
        }

        return files;
    }

    private void Keep(string key, ItemListing listing)
    {
        if (_listings.TryAdd(key, listing))
        {
            Interlocked.Exchange(ref _listingsDirty, 1);
        }
    }

    /// <summary>
    /// One email read whole, in the company of any others asked for in the next 20 ms (a file manager opening a month asks
    /// for many at once): they go as one request. Not found is the email gone since the last sync, which starts one.
    /// </summary>
    private Task<JsonElement> FetchOneAsync(string accountId, string emailId)
    {
        TaskCompletionSource<JsonElement> waiting;
        bool first;
        lock (_batchGate)
        {
            if (!_batch.TryGetValue((accountId, emailId), out waiting!))
            {
                waiting = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                _batch[(accountId, emailId)] = waiting;
            }

            first = _batch.Count == 1;
        }

        if (first)
        {
            _ = Task.Run(SendBatchAsync);
        }

        return waiting.Task;
    }

    private async Task SendBatchAsync()
    {
        await Task.Delay(20).ConfigureAwait(false);
        Dictionary<(string Account, string Id), TaskCompletionSource<JsonElement>> batch;
        lock (_batchGate)
        {
            batch = _batch;
            _batch = [];
        }

        foreach (var group in batch.GroupBy(b => b.Key.Account))
        {
            foreach (var chunk in group.Chunk(50))
            {
                try
                {
                    var found = await FetchAsync(group.Key, [.. chunk.Select(c => c.Key.Id)], _stopping.Token).ConfigureAwait(false);
                    foreach (var (key, waiting) in chunk)
                    {
                        if (found.TryGetValue(key.Id, out var e))
                        {
                            waiting.TrySetResult(e);
                        }
                        else
                        {
                            waiting.TrySetException(new VfsException(VfsError.NotFound, "the message is no longer on the server"));
                            _wake.Release();
                        }
                    }
                }
                catch (Exception ex)
                {
                    foreach (var (_, waiting) in chunk)
                    {
                        waiting.TrySetException(ex);
                    }
                }
            }
        }
    }

    /// <summary>Emails read whole (the Markdown's properties and their HTML body values), by id.</summary>
    private async Task<Dictionary<string, JsonElement>> FetchAsync(string accountId, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var list = await MailSync.GetAsync(Client, accountId, "Email", ids, JEmailFull.Properties, ct, w =>
        {
            w.WriteBoolean("fetchHTMLBodyValues", true);
            w.WriteNumber("maxBodyValueBytes", BodyValueBytes);
        }).ConfigureAwait(false);
        var found = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var e in list)
        {
            if (Json.Str(e, "id") is { } id)
            {
                found[id] = e;
            }
        }

        return found;
    }

    // ---- blobs ----

    /// <summary>
    /// A blob opened to be read: ranged requests where the server takes them (asked once, at the first large file), else
    /// spooled to the cache, one download shared by its readers. A blob never changes, so its spool is kept by its id.
    /// </summary>
    private async Task<IVfsFile> OpenBlobAsync(string accountId, string blobId, string type, string name, long length, CancellationToken ct)
    {
        if (length == 0)
        {
            return new BytesVfsFile(Array.Empty<byte>());
        }

        var address = Client.Session.Download(accountId, blobId, type, name);
        if (length >= SmallFile && _ranges is null)
        {
            using var probe = await Client.DownloadAsync(address, 0, probeRange: true, ct).ConfigureAwait(false);
            _ranges = probe.StatusCode == HttpStatusCode.PartialContent;
            Logger.LogInformation("jmap: {Host} {Takes} ranged downloads", address.Host, _ranges == true ? "takes" : "does not take");
        }

        if (length >= SmallFile && _ranges == true)
        {
            return new RandomAccessOverStream(length, (offset, t) => OpenStreamAsync(address, offset, length, t));
        }

        var spool = _spool ?? throw VfsException.Unavailable("the JMAP source has not been opened yet");
        return await spool.OpenAsync($"{accountId}/{blobId}", length, t => OpenStreamAsync(address, 0, length, t), ct).ConfigureAwait(false);
    }

    /// <summary>The blob from <paramref name="offset"/> on, its length checked against the listed one (a server's estimate would show here).</summary>
    private async Task<Stream> OpenStreamAsync(Uri address, long offset, long length, CancellationToken ct)
    {
        var response = await Client.DownloadAsync(address, offset, probeRange: false, ct).ConfigureAwait(false);
        try
        {
            long? total;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                total = response.Content.Headers.ContentRange?.Length;
            }
            else if (offset > 0)
            {
                throw VfsException.Unavailable($"{address.Host} sent the whole file where part of it was asked for");
            }
            else
            {
                total = response.Content.Headers.ContentLength;
            }

            if (total is { } t && t != length)
            {
                Logger.LogWarning("jmap: a download from {Host} is {Actual} bytes where its listing says {Listed}", address.Host, t, length);
                throw VfsException.Unavailable($"{address.Host} sent {t:N0} bytes for a file it listed as {length:N0}");
            }

            return new ResponseStream(response, await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    // ---- syncing ----

    private async Task LoopAsync(CancellationToken stopping)
    {
        try
        {
            if (_firstRead is { } first)
            {
                await first.ConfigureAwait(false);
            }
        }
        catch (Exception) when (!stopping.IsCancellationRequested)
        {
            // said by SyncAsync
        }

        while (!stopping.IsCancellationRequested)
        {
            var wait = _lastFailure is not null ? RetryAfter : _settings.Refresh ?? Timeout.InfiniteTimeSpan;
            try
            {
                await _wake.WaitAsync(wait, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await SyncAsync(stopping).ConfigureAwait(false);
            }
            catch (Exception) when (!stopping.IsCancellationRequested)
            {
                // said by SyncAsync; tried again after RetryAfter
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Brings every account up to date (docs/spec.md 7.3): read whole where nothing is held, else its changes; read whole
    /// again where the server cannot say what changed. The tree is rebuilt and swapped when anything shown changed. One at a time.
    /// </summary>
    private async Task SyncAsync(CancellationToken ct)
    {
        await _syncing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Client.SessionStale)
            {
                await RefreshSessionAsync(ct).ConfigureAwait(false);
            }

            var changed = _tree is null;
            foreach (var index in _indexes)
            {
                changed |= await SyncAccountAsync(index, ct).ConfigureAwait(false);
            }

            if (changed)
            {
                Swap();
            }

            _lastFailure = null;
            HoldDegraded("token", null);
            MarkHealthy();
            SaveIndex(force: false);
            SaveListings();
        }
        catch (JmapAuthException ex)
        {
            _lastFailure = ex.Message;
            HoldDegraded("token", ex.Message);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _lastFailure = Said(ex);
            Logger.LogWarning(ex, "jmap: reading {Host} failed", Host);
            MarkDegraded($"{Host}: {Said(ex)}");
            throw;
        }
        finally
        {
            _syncing.Release();
        }
    }

    private async Task<bool> SyncAccountAsync(AccountIndex index, CancellationToken ct)
    {
        if (!_accounts.Any(a => a.Id == index.AccountId))
        {
            return false;
        }

        if (index.IsRead)
        {
            try
            {
                var result = await WithLimitsAsync(() => MailSync.ChangesAsync(Client, index, ct)).ConfigureAwait(false);
                Forget(index.AccountId, result.Destroyed);
                return result.Changed;
            }
            catch (JmapMethodException ex) when (ex.Type == "cannotCalculateChanges")
            {
                Logger.LogInformation("jmap: {Host} cannot say what changed in an account since it was last read; reading it whole", Host);
            }
        }

        var account = _accounts.First(a => a.Id == index.AccountId);
        var before = new HashSet<string>(index.Emails.Keys, StringComparer.Ordinal);
        var fresh = await WithLimitsAsync(() => MailSync.ReadAllAsync(Client, account, (done, total) =>
        {
            if (_tree is null)
            {
                Context.ReportProgress(total is { } t ? $"Reading {account.Name}: {done:N0} of {t:N0} messages" : $"Reading {account.Name}: {done:N0} messages", total is > 0 ? (double)done / total.Value : null);
            }
        }, ct)).ConfigureAwait(false);
        index.ReplaceWith(fresh);
        before.ExceptWith(fresh.Emails.Keys);
        Forget(index.AccountId, [.. before]);
        return true;
    }

    /// <summary>A step tried again (twice at most) after the server says a limit was passed: the client has lowered it, and the batches follow.</summary>
    private static async Task<T> WithLimitsAsync<T>(Func<Task<T>> step)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await step().ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < 3 && ex is JmapRequestException { IsLimit: true } or JmapMethodException { Type: "requestTooLarge" })
            {
            }
        }
    }

    /// <summary>The session read again (its state moved): an account no longer shared is emptied and said; one back is read whole.</summary>
    private async Task RefreshSessionAsync(CancellationToken ct)
    {
        var session = await Client.DiscoverAsync(_settings.SessionUrl!, _settings.IsBareHost, ct).ConfigureAwait(false);
        var (accounts, problem) = AccountChoice.Select(session, _settings.AccountNames);
        var gone = _indexes.Where(i => !accounts.Any(a => a.Id == i.AccountId)).ToList();
        foreach (var index in gone)
        {
            index.ReplaceWith(new AccountIndex(index.AccountId, index.Name));
        }

        // with every account shown (*), one newly shared joins; it is read whole by the sync that follows
        foreach (var account in accounts.Where(a => !_indexes.Any(i => i.AccountId == a.Id)))
        {
            _indexes.Add(new AccountIndex(account.Id, account.Name));
        }

        HoldDegraded("accounts", gone.Count == 0 && problem is null ? null : problem ?? $"no longer shared with you: {string.Join(", ", gone.Select(g => g.Name))}");
        _accounts = accounts;
    }

    /// <summary>Emails gone: their kept listings and made files go too.</summary>
    private void Forget(string accountId, IReadOnlyList<string> emailIds)
    {
        foreach (var id in emailIds)
        {
            var key = accountId + "/" + id;
            if (_listings.TryRemove(key, out _))
            {
                Interlocked.Exchange(ref _listingsDirty, 1);
            }

            _made.TryRemove(key, out _);
        }
    }

    // ---- what is kept between starts ----

    private string IndexPath => Path.Combine(Context.StateDirectory, KeptFile.IndexName);

    private string ListingsPath => Path.Combine(Context.StateDirectory, KeptFile.ListingsName);

    private string Shape => string.Join(",", _accounts.Select(a => a.Id));

    private void LoadKept(JmapSession session)
    {
        var sessionKey = _settings.SessionUrl!.AbsoluteUri;
        var kept = KeptFile.LoadIndex(IndexPath);
        var usable = kept is { Version: KeptFile.Version } && kept.Session == sessionKey;
        _indexes = [.. _accounts.Select(a =>
        {
            var data = usable ? kept!.Accounts.FirstOrDefault(d => d.AccountId == a.Id) : null;
            var index = data is null ? new AccountIndex(a.Id, a.Name) : AccountIndex.FromData(data);
            index.Name = a.Name;
            return index;
        })];
        _savedStates = States();

        var listings = KeptFile.LoadListings(ListingsPath);
        if (listings is { Version: KeptFile.Version } && listings.Session == sessionKey)
        {
            foreach (var (key, listing) in listings.Items)
            {
                _listings[key] = listing;
            }
        }

        Logger.LogDebug("jmap: kept index {Usable} for {Session}; {Listings} message listings kept", usable ? "read" : "not read", session.ApiUrl.Host, _listings.Count);
    }

    private string States() => string.Join("|", _indexes.Select(i => $"{i.AccountId}:{i.MailboxState}:{i.EmailState}:{i.Emails.Count}"));

    /// <summary>The index saved when its states have moved since it was last saved (at most every 30 s unless forced).</summary>
    private void SaveIndex(bool force)
    {
        var states = States();
        if (states == _savedStates || !_indexes.Any(i => i.IsRead) || (!force && DateTimeOffset.UtcNow - _savedAt < SaveEvery))
        {
            return;
        }

        KeptFile.SaveIndex(IndexPath, new MailIndexData(KeptFile.Version, _settings.SessionUrl!.AbsoluteUri, Shape, [.. _indexes.Where(i => i.IsRead).Select(i => i.ToData())]));
        _savedStates = states;
        _savedAt = DateTimeOffset.UtcNow;
    }

    private void SaveListings()
    {
        if (Interlocked.Exchange(ref _listingsDirty, 0) == 0)
        {
            return;
        }

        KeptFile.SaveListings(ListingsPath, new ItemListingsData(KeptFile.Version, _settings.SessionUrl!.AbsoluteUri, new Dictionary<string, ItemListing>(_listings, StringComparer.Ordinal)));
    }

    private static string Said(Exception ex) => ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message;

    /// <summary>A response's body that disposes the response when it is disposed.</summary>
    private sealed class ResponseStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
