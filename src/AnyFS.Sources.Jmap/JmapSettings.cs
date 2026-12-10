using System.Net;
using System.Net.Sockets;
using AnyFS.Sdk;

namespace AnyFS.Sources.Jmap;

/// <summary>A JMAP mail server and the token it is read with (docs/spec.md 2).</summary>
public sealed class JmapSettings
{
    public const string FastmailSession = "https://api.fastmail.com/jmap/session";

    [Setting("Server", Required = true, Primary = true, Order = 0, Placeholder = FastmailSession,
        Hint = "The server's JMAP session address, or just its host (mail.example.com), whose /.well-known/jmap is then asked. Fastmail's is https://api.fastmail.com/jmap/session.")]
    public string Server { get; set; } = FastmailSession;

    [Setting("API token", Secret = true, Required = true, Order = 1,
        Hint = "A bearer token for the account. On Fastmail: Settings, Privacy & Security, Manage API tokens, New API token, of type JMAP with the scopes Email and Read-only access. AnyFS only reads, and a read-only token keeps it so.")]
    public string Token { get; set; } = "";

    [Setting("Accounts", Order = 2, Placeholder = "empty: your own mail",
        Hint = "Empty shows your own mail account. * shows every mail account the token reaches (mailboxes shared with you included), each as a folder; so does a list of accounts by name, separated by commas.")]
    public string? Accounts { get; set; }

    [Setting("Show empty folders", Advanced = true, Order = 3,
        Hint = "Mailboxes with nothing in them (and no folder below with anything), which are otherwise left out.")]
    public bool ShowEmpty { get; set; }

    [Setting("Look for changes every (minutes)", Advanced = true, Order = 4,
        Hint = "How often the server is asked what changed since it was last asked: one small request per account, and only the messages that came, went or moved are read. New mail shows up within this. 0 asks at the start only.")]
    public int RefreshMinutes { get; set; } = 5;

    [Setting("Requests at a time", Advanced = true, Order = 5,
        Hint = "How many requests AnyFS has open with the server at once, and as many downloads; never more than the server's own limit allows.")]
    public int Concurrency { get; set; } = 4;

    [Setting("Trust any certificate", Advanced = true, Order = 6,
        Hint = "Accept the server's HTTPS certificate whatever it is (a test server with a self-signed one). Off for a real server.")]
    public bool TrustAnyCertificate { get; set; }

    /// <summary>The session address (<see cref="Tidy"/>), or null while the server is no http(s) address.</summary>
    internal Uri? SessionUrl => Tidy(Server).Url;

    /// <summary>Whether the session address was made from a host alone: its well-known address may redirect to another site.</summary>
    internal bool IsBareHost => Tidy(Server).BareHost;

    internal TimeSpan? Refresh => RefreshMinutes <= 0 ? null : TimeSpan.FromMinutes(Math.Min(RefreshMinutes, 24 * 60));

    /// <summary>Whether each account is a folder at the root: decided by the setting alone, so that a share coming or going moves nothing.</summary>
    internal bool PerAccount => AccountNames.Count > 1 || AccountNames is ["*"];

    /// <summary>The accounts asked for: none for your own, "*" for all, else names or ids.</summary>
    internal IReadOnlyList<string> AccountNames
        => (Accounts ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is var names && names.Contains("*") ? ["*"] : names;

    /// <summary>
    /// The server tidied: https:// where no scheme was given; a host alone (no path) is its well-known JMAP address
    /// (RFC 8620 2.2); no fragment.
    /// </summary>
    internal static (Uri? Url, bool BareHost) Tidy(string? server)
    {
        var text = (server ?? "").Trim();
        if (text.Length == 0)
        {
            return (null, false);
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
        {
            return (null, false);
        }

        if (uri.AbsolutePath is "" or "/" && uri.Query.Length == 0)
        {
            // Not UriBuilder(scheme, host, port, path): the trimmed AnyFS host does not keep that constructor (MissingMethodException).
            return (new UriBuilder(uri.Scheme, uri.Host, uri.Port) { Path = "/.well-known/jmap" }.Uri, true);
        }

        return (new UriBuilder(uri) { Fragment = "" }.Uri, false);
    }

    /// <summary>Whether a token may go to this host over plain http: this computer, or a private address.</summary>
    internal static bool IsLocal(Uri url)
    {
        if (url.IsLoopback || url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(url.Host.Trim('[', ']'), out var ip))
        {
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
        }

        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }
}

/// <summary>Which of the session's accounts are shown (docs/spec.md 4.1): the setting's, in its order.</summary>
internal static class AccountChoice
{
    /// <summary>The accounts shown, or why none can be (an account named that the session does not have).</summary>
    public static (IReadOnlyList<JmapAccount> Accounts, string? Problem) Select(JmapSession session, IReadOnlyList<string> names)
    {
        var mail = session.Accounts.Where(a => a.HasMail).ToList();
        if (mail.Count == 0)
        {
            return ([], "The session has no mail account: the token may have no mail scope.");
        }

        var primary = mail.FirstOrDefault(a => a.Id == session.PrimaryMailAccount) ?? mail.FirstOrDefault(a => a.IsPersonal) ?? mail[0];
        if (names.Count == 0)
        {
            return ([primary], null);
        }

        if (names is ["*"])
        {
            return ([primary, .. mail.Where(a => a != primary).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)], null);
        }

        var chosen = new List<JmapAccount>();
        foreach (var name in names)
        {
            var account = mail.FirstOrDefault(a => a.Id == name) ?? mail.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (account is null)
            {
                return ([], $"The session has no mail account \"{name}\". It has: {string.Join(", ", mail.Select(a => a.Name))}.");
            }

            if (!chosen.Contains(account))
            {
                chosen.Add(account);
            }
        }

        return (chosen, null);
    }
}
