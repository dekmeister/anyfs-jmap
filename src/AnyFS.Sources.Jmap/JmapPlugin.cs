using System.Diagnostics.CodeAnalysis;
using AnyFS.Sdk;

namespace AnyFS.Sources.Jmap;

/// <summary>
/// JMAP mail (type <c>jmap</c>, folder <c>jmap</c>): a JMAP server's mail (RFC 8620, RFC 8621), Fastmail's first among them,
/// read-only with a bearer token, in the Outlook source's mail layout. Written as a third-party plugin against
/// <c>AnyFS.Sdk</c> alone, so that it can move into AnyFS as a built-in source with its type id and settings unchanged.
/// </summary>
public sealed class JmapPlugin : ISourcePlugin, IValidatable, ITestable
{
    public string TypeId => "jmap";

    public string DisplayName => "JMAP mail";

    public string Description => "Mail on a JMAP server (Fastmail, Stalwart, Cyrus and others), read with an API token: each mailbox a folder, its messages by year and month, each message a folder with its Markdown, its .eml and its attachments, as the Outlook source shows mail. Read-only.";

    public string TypeFolder => "jmap";

    public Stream? OpenIcon() => null;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
    public Type SettingsType => typeof(JmapSettings);

    public object CreateDefaultSettings() => new JmapSettings();

    public ISource CreateSource(object settings) => new JmapSource((JmapSettings)settings);

    /// <summary>The server's host without an <c>api.</c> or <c>jmap.</c> in front (<c>fastmail.com</c>); one account named, its name.</summary>
    public string? SuggestName(object settings)
    {
        var s = (JmapSettings)settings;
        if (s.AccountNames is [var only] && only != "*")
        {
            var named = SafeNames.Suggested(only);
            return named.Length == 0 ? null : named;
        }

        if (s.SessionUrl is not { } url)
        {
            return null;
        }

        var host = url.Host;
        foreach (var prefix in new[] { "api.", "jmap." })
        {
            if (host.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && host.Count(c => c == '.') >= 2)
            {
                host = host[prefix.Length..];
            }
        }

        var safe = SafeNames.Suggested(host);
        return safe.Length == 0 ? null : safe;
    }

    /// <summary>The server stored trimmed, with its scheme; a host alone is kept as given (it says to ask the well-known address).</summary>
    public void NormaliseSettings(object settings)
    {
        var s = (JmapSettings)settings;
        var text = (s.Server ?? "").Trim();
        if (text.Length > 0 && !text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        s.Server = text;
        s.Token = (s.Token ?? "").Trim();
        s.Accounts = string.IsNullOrWhiteSpace(s.Accounts) ? null : string.Join(", ", s.AccountNames);
    }

    public IEnumerable<ValidationMessage> Validate(object settings)
    {
        var s = (JmapSettings)settings;
        if (s.SessionUrl is not { } url)
        {
            yield return new ValidationMessage("The server is an https address or a host name, like https://api.fastmail.com/jmap/session or mail.example.com.", nameof(JmapSettings.Server));
        }
        else if (url.Scheme == Uri.UriSchemeHttp && !JmapSettings.IsLocal(url))
        {
            yield return new ValidationMessage("Over plain http the token would cross the network unencrypted: use https (plain http is accepted for this computer and private addresses only).", nameof(JmapSettings.Server));
        }

        if (string.IsNullOrWhiteSpace(s.Token))
        {
            yield return new ValidationMessage("An API token is needed. On Fastmail: Settings, Privacy & Security, Manage API tokens, with the scopes Email and Read-only access.", nameof(JmapSettings.Token));
        }

        if (s.RefreshMinutes is < 0 or > 24 * 60)
        {
            yield return new ValidationMessage("Look for changes every must be between 0 and 1440 minutes (a day).", nameof(JmapSettings.RefreshMinutes));
        }

        if (s.Concurrency is < 1 or > 16)
        {
            yield return new ValidationMessage("Requests at a time must be between 1 and 16.", nameof(JmapSettings.Concurrency));
        }
    }

    public Task<TestResult> TestAsync(object settings, IProgress<string> progress, CancellationToken ct)
        => TestAsync((JmapSettings)settings, progress, handler: null, ct);

    /// <summary>Reads the session as the source will, and counts what each account shown holds.</summary>
    internal static async Task<TestResult> TestAsync(JmapSettings s, IProgress<string> progress, HttpMessageHandler? handler, CancellationToken ct)
    {
        if (s.SessionUrl is not { } url)
        {
            return new TestResult(false, "The server is not an http or https address.");
        }

        try
        {
            using var client = new JmapClient(s.Token, handler ?? JmapClient.CreateHandler(s.TrustAnyCertificate, watcher: null), s.Concurrency);
            progress.Report($"Reading the JMAP session at {url.Host}");
            var session = await client.DiscoverAsync(url, s.IsBareHost, ct).ConfigureAwait(false);
            var (accounts, problem) = AccountChoice.Select(session, s.AccountNames);
            if (problem is not null)
            {
                return new TestResult(false, problem);
            }

            var lines = new List<string>();
            var writable = new List<string>();
            foreach (var account in accounts)
            {
                progress.Report($"Counting {account.Name}");
                var answers = await client.CallAsync(
                [
                    new JmapCall("Mailbox/get", "m", w =>
                    {
                        w.WriteString("accountId", account.Id);
                        w.WriteNull("ids");
                        w.Strings("properties", ["id"]);
                    }),
                    new JmapCall("Email/query", "q", w =>
                    {
                        w.WriteString("accountId", account.Id);
                        w.WriteNumber("limit", 0);
                        w.WriteBoolean("calculateTotal", true);
                    }),
                ], ct).ConfigureAwait(false);
                var mailboxes = answers.Get("m", "Mailbox/get").TryGetProperty("list", out var list) ? list.GetArrayLength() : 0;
                var total = Json.Long(answers.Get("q", "Email/query"), "total");
                lines.Add($"{account.Name}: {mailboxes:N0} mailboxes, {(total is { } t ? t.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) : "an unknown number of")} messages");
                if (!account.IsReadOnly)
                {
                    writable.Add(account.Name);
                }
            }

            var warning = writable.Count == 0 ? "" : $" Note: this token can change mail in {string.Join(", ", writable)}. AnyFS only reads, but a token with Read-only access is safer (see the README).";
            return new TestResult(true, $"Found the JMAP session at {session.ApiUrl.Host} ({session.Limits}). {string.Join("; ", lines)}.{warning}");
        }
        catch (JmapAuthException ex)
        {
            return new TestResult(false, ex.Message);
        }
        catch (SourceFailedException ex)
        {
            return new TestResult(false, ex.Message);
        }
        catch (Exception ex) when (ex is JmapHttpException or JmapMethodException or JmapRequestException or VfsException)
        {
            return new TestResult(false, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return new TestResult(false, $"Could not reach {url.Host}: {ex.Message}");
        }
    }
}
