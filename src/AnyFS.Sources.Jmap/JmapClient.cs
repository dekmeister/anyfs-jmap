using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AnyFS.Sdk;

namespace AnyFS.Sources.Jmap;

/// <summary>One method call of a request (RFC 8620 3.2): its name, its call id, and its arguments as written.</summary>
internal sealed record JmapCall(string Name, string Id, Action<Utf8JsonWriter> Arguments);

/// <summary>A method call's answer: its name ("error" for a method error) and arguments.</summary>
internal sealed record JmapAnswer(string Name, string Id, JsonElement Arguments);

/// <summary>The server refused the token (401): it was revoked, has expired, or was never right.</summary>
internal sealed class JmapAuthException(string message) : Exception(message);

/// <summary>A request-level problem (RFC 8620 3.6.1): <c>urn:ietf:params:jmap:error:limit</c> and the like.</summary>
internal sealed class JmapRequestException(string type, string? limit, string message) : Exception(message)
{
    public string Type => type;

    /// <summary>For a limit problem, which limit was passed (<c>maxCallsInRequest</c>).</summary>
    public string? Limit => limit;

    public bool IsLimit => type.EndsWith(":limit", StringComparison.Ordinal);
}

/// <summary>A method-level error (RFC 8620 3.6.2): <c>cannotCalculateChanges</c>, <c>requestTooLarge</c>, <c>accountNotFound</c> …</summary>
internal sealed class JmapMethodException(string method, string type, string? description)
    : Exception($"{method} failed: {type}{(string.IsNullOrEmpty(description) ? "" : " (" + description + ")")}")
{
    public string Method => method;

    public string Type => type;
}

/// <summary>An HTTP answer other than success that is not one of the above (5xx, 404 …).</summary>
internal sealed class JmapHttpException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status => status;
}

/// <summary>What a request's answers say: each call's answer by its id, and the session state the server is at.</summary>
internal sealed class JmapAnswers(IReadOnlyList<JmapAnswer> answers, string? sessionState)
{
    public IReadOnlyList<JmapAnswer> All => answers;

    public string? SessionState => sessionState;

    /// <summary>The arguments of call <paramref name="id"/>'s answer of <paramref name="name"/>; a method error is thrown.</summary>
    public JsonElement Get(string id, string name)
    {
        foreach (var a in answers)
        {
            if (a.Id != id)
            {
                continue;
            }

            if (a.Name == "error")
            {
                throw new JmapMethodException(name, Json.Str(a.Arguments, "type") ?? "serverFail", Json.Str(a.Arguments, "description"));
            }

            if (a.Name == name)
            {
                return a.Arguments;
            }
        }

        throw new JmapMethodException(name, "serverFail", "the server's answer has no response to this call");
    }
}

/// <summary>
/// A JMAP server, asked with a bearer token (docs/spec.md 3, 8, 9): the session found from its well-known address, method
/// calls batched into requests within the session's limits, blobs downloaded. Redirects are followed here, not by the
/// handler: .NET drops the Authorization header on a redirect, and the token is to go only where it is meant to (https,
/// the same site, or anywhere a bare host's well-known address sends it when that was what was asked for).
/// </summary>
internal sealed class JmapClient : IDisposable
{
    private const int MaxRedirects = 5;
    private const int Tries = 5;

    private static readonly string[] Using = [Capabilities.Core, Capabilities.Mail];

    private readonly string _token;
    private readonly HttpClient _http;
    private SemaphoreSlim _requests;
    private SemaphoreSlim _downloads;
    private int _gateSize;
    private readonly int _wanted;
    private JmapSession? _session;
    private JmapLimits _limits = JmapLimits.Default;

    /// <param name="concurrency">Requests at a time wanted (the setting), capped by the session's <c>maxConcurrentRequests</c>.</param>
    public JmapClient(string token, HttpMessageHandler handler, int concurrency)
    {
        _token = token.Trim();
        _wanted = Math.Max(1, concurrency);
        _gateSize = _wanted;
        _requests = new SemaphoreSlim(_wanted);
        _downloads = new SemaphoreSlim(_wanted);
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(100) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AnyFS-JMAP/" + typeof(JmapClient).Assembly.GetName().Version?.ToString(3));
    }

    public JmapSession Session => _session ?? throw VfsException.Unavailable("the JMAP session has not been read yet");

    /// <summary>The limits in force: the session's, lowered where the server has since said one was passed.</summary>
    public JmapLimits Limits => _limits;

    /// <summary>Set when an answer's session state was not the session's: the session is to be read again (accounts may have come or gone).</summary>
    public bool SessionStale { get; private set; }

    /// <summary>
    /// The handler a source sends through: decompressing, no redirects of its own, any certificate taken where asked, and the
    /// host's watcher told of each request (plugin-authoring.md). HttpClientHandler, as anyfs-wordpress explains.
    /// </summary>
    public static HttpMessageHandler CreateHandler(bool trustAnyCertificate, IUpstreamWatcher? watcher)
    {
        var inner = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            MaxConnectionsPerServer = 8,
        };
        if (trustAnyCertificate)
        {
            inner.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }

        return UpstreamRequestsHandler.Around(inner, watcher);
    }

    /// <summary>
    /// Reads the session (RFC 8620 2.) from <paramref name="sessionUrl"/>. <paramref name="bareHost"/> says the address was
    /// made from a host alone (<c>https://host/.well-known/jmap</c>), whose redirect may go to another site's API.
    /// </summary>
    public async Task<JmapSession> DiscoverAsync(Uri sessionUrl, bool bareHost, CancellationToken ct)
    {
        using var response = await SendAsync(_ => new HttpRequestMessage(HttpMethod.Get, sessionUrl), sessionUrl, sessionUrl, allowOtherSite: bareHost, gate: null, ct).ConfigureAwait(false);
        var final = response.RequestMessage?.RequestUri ?? sessionUrl;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new JmapAuthException($"{final.Host} refused the API token (401): it may have been revoked or have expired. Make a new one (see the README: a read-only mail token).");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new JmapHttpException(response.StatusCode, $"{UpstreamRequestsHandler.Shown(final)} answered {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new SourceFailedException($"{UpstreamRequestsHandler.Shown(final)} is not a JMAP session: its answer is not JSON.", permanent: true);
        }

        using (doc)
        {
            var session = JmapSession.From(doc.RootElement, final)
                ?? throw new SourceFailedException($"{UpstreamRequestsHandler.Shown(final)} is not a JMAP mail server's session (it offers no {Capabilities.Mail}), or the token has no mail access.", permanent: true);
            Use(session);
            return session;
        }
    }

    /// <summary>Sends the calls as one request and reads the answers. Calls are never more than the session's limit: callers batch by <see cref="Limits"/>.</summary>
    public async Task<JmapAnswers> CallAsync(IReadOnlyList<JmapCall> calls, CancellationToken ct)
    {
        var session = Session;
        if (calls.Count > _limits.MaxCallsInRequest)
        {
            throw new InvalidOperationException($"{calls.Count} calls in one request is past the server's {_limits.MaxCallsInRequest}");
        }

        var body = Body(calls);
        if (body.Length > _limits.MaxSizeRequest)
        {
            throw new JmapRequestException("urn:ietf:params:jmap:error:limit", "maxSizeRequest", $"a request of {body.Length} bytes is past the server's {_limits.MaxSizeRequest}");
        }

        for (var attempt = 1; ; attempt++)
        {
            using var response = await SendAsync(_ =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, session.ApiUrl) { Content = new ByteArrayContent(body) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return request;
            }, session.ApiUrl, session.SessionUrl, allowOtherSite: false, _requests, ct).ConfigureAwait(false);

            if (await RetryAfterAsync(response, attempt, ct).ConfigureAwait(false))
            {
                continue;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new JmapAuthException($"{session.ApiUrl.Host} refused the API token (401): it may have been revoked or have expired. Make a new one (see the README).");
            }

            var media = response.Content.Headers.ContentType?.MediaType ?? "";
            if (!response.IsSuccessStatusCode)
            {
                if (media.Contains("json", StringComparison.OrdinalIgnoreCase))
                {
                    using var problem = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                    if (Json.Str(problem.RootElement, "type") is { } type)
                    {
                        var limit = Json.Str(problem.RootElement, "limit");
                        if (limit is not null)
                        {
                            Lower(limit);
                        }

                        throw new JmapRequestException(type, limit, $"{session.ApiUrl.Host} refused the request: {type}{(limit is null ? "" : " " + limit)} {Json.Str(problem.RootElement, "detail")}".TrimEnd());
                    }
                }

                throw new JmapHttpException(response.StatusCode, $"{UpstreamRequestsHandler.Shown(session.ApiUrl)} answered {(int)response.StatusCode} {response.ReasonPhrase}");
            }

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;
            var answers = new List<JmapAnswer>();
            if (root.TryGetProperty("methodResponses", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 3 && item[0].ValueKind == JsonValueKind.String && item[2].ValueKind == JsonValueKind.String)
                    {
                        answers.Add(new JmapAnswer(item[0].GetString()!, item[2].GetString()!, item[1].Clone()));
                    }
                }
            }

            var state = Json.Str(root, "sessionState");
            if (state is not null && state != session.State)
            {
                SessionStale = true;
            }

            return new JmapAnswers(answers, state);
        }
    }

    /// <summary>
    /// Opens a blob to be read, from <paramref name="from"/> on where that is more than 0 or <paramref name="probeRange"/> asks
    /// for a Range header anyway. Returns the response, whose status says whether the range was taken (206) or not (200).
    /// </summary>
    public async Task<HttpResponseMessage> DownloadAsync(Uri address, long from, bool probeRange, CancellationToken ct)
    {
        var session = Session;
        for (var attempt = 1; ; attempt++)
        {
            var response = await SendAsync(_ =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, address);
                if (from > 0 || probeRange)
                {
                    request.Headers.Range = new RangeHeaderValue(from, null);
                }

                return request;
            }, address, DownloadOrigin(address, session.SessionUrl), allowOtherSite: false, _downloads, ct, headersOnly: true).ConfigureAwait(false);
            try
            {
                if (await RetryAfterAsync(response, attempt, ct).ConfigureAwait(false))
                {
                    response.Dispose();
                    continue;
                }

                if (response.IsSuccessStatusCode)
                {
                    return response;
                }

                // the host alone: a download's address names the file, and an attachment's name is the mail's business
                var said = $"{address.Host} answered {(int)response.StatusCode} to a download";
                throw response.StatusCode switch
                {
                    HttpStatusCode.NotFound or HttpStatusCode.Gone => new VfsException(VfsError.NotFound, said),
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new VfsException(VfsError.AccessDenied, said),
                    _ => new VfsException(VfsError.Unavailable, said),
                };
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _requests.Dispose();
        _downloads.Dispose();
    }

    /// <summary>Takes a session's limits; the gates follow its <c>maxConcurrentRequests</c>.</summary>
    private void Use(JmapSession session)
    {
        _session = session;
        _limits = session.Limits;
        SessionStale = false;
        var size = Math.Min(_wanted, session.Limits.MaxConcurrentRequests);
        if (size != _gateSize)
        {
            // requests already in flight hold the old gates to their end; new ones queue at the new
            _requests = new SemaphoreSlim(size);
            _downloads = new SemaphoreSlim(size);
            _gateSize = size;
        }
    }

    /// <summary>A limit the server says was passed, lowered for the rest of the session: halved, at least 1.</summary>
    internal void Lower(string limit)
    {
        _limits = limit switch
        {
            "maxCallsInRequest" => _limits with { MaxCallsInRequest = Math.Max(1, _limits.MaxCallsInRequest / 2) },
            "maxObjectsInGet" => _limits with { MaxObjectsInGet = Math.Max(1, _limits.MaxObjectsInGet / 2) },
            "maxSizeRequest" => _limits with { MaxSizeRequest = Math.Max(1024, _limits.MaxSizeRequest / 2) },
            "maxConcurrentRequests" => _limits with { MaxConcurrentRequests = Math.Max(1, _limits.MaxConcurrentRequests / 2) },
            _ => _limits,
        };
    }

    /// <summary>
    /// Whether to send again after a 429 or 503: after the wait its Retry-After asks, or 1, 2, 4 … 60 s; the wait first put to
    /// the host's patience for a person's call (<see cref="UpstreamPatience.ThrowIfOutlasted"/>). False once tried <see cref="Tries"/> times.
    /// </summary>
    private static async Task<bool> RetryAfterAsync(HttpResponseMessage response, int attempt, CancellationToken ct)
    {
        if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) || attempt >= Tries)
        {
            return false;
        }

        var wait = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - DateTimeOffset.UtcNow,
            _ => TimeSpan.FromSeconds(Math.Min(60, 1 << (attempt - 1))),
        };
        if (wait < TimeSpan.Zero)
        {
            wait = TimeSpan.Zero;
        }

        if (wait > TimeSpan.FromMinutes(5))
        {
            return false;
        }

        UpstreamPatience.ThrowIfOutlasted(wait, response.RequestMessage?.RequestUri?.Host ?? "The server");
        await Task.Delay(wait, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Sends a request, following redirects here: the token goes with it only over https (or to the very host it was first
    /// meant for), and to another site only where <paramref name="allowOtherSite"/>.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(Func<Uri, HttpRequestMessage> make, Uri address, Uri origin, bool allowOtherSite, SemaphoreSlim? gate, CancellationToken ct, bool headersOnly = false)
    {
        var target = address;
        for (var hop = 0; ; hop++)
        {
            var request = make(target);
            request.RequestUri = target;
            if (MaySendToken(target, origin, allowOtherSite))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            }

            HttpResponseMessage response;
            if (gate is not null)
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
            }

            try
            {
                response = await _http.SendAsync(request, headersOnly ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            }
            finally
            {
                gate?.Release();
            }

            // the request that was answered, whatever a handler did with it: relative addresses in the answer are relative to it
            response.RequestMessage = request;
            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location && hop < MaxRedirects)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(target, location);
                response.Dispose();
                if (!SameSite(next, origin) && !allowOtherSite)
                {
                    throw new SourceFailedException($"{UpstreamRequestsHandler.Shown(target)} redirects to {next.Host}, another site: AnyFS does not send the token there. Give that address as the server if it is right.", permanent: true);
                }

                target = next;
                continue;
            }

            return response;
        }
    }

    /// <summary>
    /// The site a download's token is judged against. An https download host is the one the session itself names (Fastmail's is
    /// another domain than its API's), so it is its own origin; plain http stays tied to the host the session was asked on.
    /// </summary>
    internal static Uri DownloadOrigin(Uri download, Uri sessionUrl) => download.Scheme == Uri.UriSchemeHttps ? download : sessionUrl;

    /// <summary>Whether the token may go to <paramref name="target"/>: https to the same site, or another where allowed; plain http only to the host first asked.</summary>
    internal static bool MaySendToken(Uri target, Uri origin, bool allowOtherSite)
    {
        if (target.Scheme == Uri.UriSchemeHttps)
        {
            return allowOtherSite || SameSite(target, origin);
        }

        return target.Scheme == Uri.UriSchemeHttp && origin.Scheme == Uri.UriSchemeHttp && string.Equals(target.Authority, origin.Authority, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether two addresses are on one site: the same host, or the same last two labels of a name (api.fastmail.com and fastmail.com).</summary>
    internal static bool SameSite(Uri a, Uri b)
    {
        if (string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (a.HostNameType != UriHostNameType.Dns || b.HostNameType != UriHostNameType.Dns)
        {
            return false;
        }

        static string Site(string host)
        {
            var labels = host.TrimEnd('.').Split('.');
            return labels.Length <= 2 ? host : string.Join('.', labels[^2..]);
        }

        return string.Equals(Site(a.Host), Site(b.Host), StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] Body(IReadOnlyList<JmapCall> calls)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartArray("using");
            foreach (var u in Using)
            {
                w.WriteStringValue(u);
            }

            w.WriteEndArray();
            w.WriteStartArray("methodCalls");
            foreach (var call in calls)
            {
                w.WriteStartArray();
                w.WriteStringValue(call.Name);
                w.WriteStartObject();
                call.Arguments(w);
                w.WriteEndObject();
                w.WriteStringValue(call.Id);
                w.WriteEndArray();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }
}

/// <summary>Writing method arguments.</summary>
internal static class JmapWrite
{
    public static void Strings(this Utf8JsonWriter w, string name, IEnumerable<string> values)
    {
        w.WriteStartArray(name);
        foreach (var v in values)
        {
            w.WriteStringValue(v);
        }

        w.WriteEndArray();
    }

    /// <summary>A result reference (RFC 8620 3.7): <c>"#name": { resultOf, name, path }</c>.</summary>
    public static void Reference(this Utf8JsonWriter w, string property, string resultOf, string method, string path)
    {
        w.WriteStartObject("#" + property);
        w.WriteString("resultOf", resultOf);
        w.WriteString("name", method);
        w.WriteString("path", path);
        w.WriteEndObject();
    }

    public static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);
}
