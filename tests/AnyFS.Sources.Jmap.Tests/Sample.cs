using System.Globalization;
using System.Text;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using Microsoft.Extensions.Logging;

namespace AnyFS.Sources.Jmap.Tests;

/// <summary>
/// The mailbox the tests share the shape of. Invented from end to end (example.test): no message here, or anywhere in
/// these tests, comes from a real mailbox.
/// </summary>
internal static class Sample
{
    public const string Me = "A1";
    public const string Shared = "A2";

    public static readonly DateTimeOffset Oct24 = new(2026, 10, 24, 10, 57, 29, TimeSpan.Zero);

    /// <summary>A picture of more than a megabyte, for ranged reads.</summary>
    public static readonly byte[] Big = Enumerable.Range(0, (1 << 20) + 4321).Select(i => (byte)(i * 7)).ToArray();

    public static FakeEmail Quarterly { get; private set; } = null!;

    public static FakeJmap Server()
    {
        var jmap = new FakeJmap();
        jmap.Accounts.Add(new FakeAccount(Me, "tester@example.test"));
        jmap.AddMailbox(Me, FakeJmap.Mailbox("inbox", "Inbox", role: "inbox", sortOrder: 1));
        jmap.AddMailbox(Me, FakeJmap.Mailbox("archive", "Archive", role: "archive", sortOrder: 2));
        jmap.AddMailbox(Me, FakeJmap.Mailbox("projects", "Projects", parentId: "inbox"));
        jmap.AddMailbox(Me, FakeJmap.Mailbox("work", "Work", sortOrder: 3));
        jmap.AddMailbox(Me, FakeJmap.Mailbox("empty", "Empty", sortOrder: 4));

        Quarterly = new FakeEmail
        {
            Id = "M-quarterly",
            MailboxIds = ["inbox", "work"],
            ReceivedAt = Oct24,
            SentAt = Oct24.AddMinutes(-5),
            From = ("Adele Vance", "adele@example.test"),
            To = [("Bob Builder", "bob@example.test"), (null, "carol@example.test")],
            Cc = [("Dee", "dee@example.test")],
            Subject = "Quarterly figures",
            Importance = "high",
            Html = "<html><head><style>p{color:red}</style><title>x</title></head><body><p>Hello <b>team</b>,</p>"
                + "<table><tr><td>Revenue</td><td>up</td></tr></table>"
                + "<p><img src=\"cid:chart@example.test\" alt=\"chart\"><img src=\"https://track.example.test/p.gif\" width=\"1\" height=\"1\"></p>"
                + "<blockquote><p>earlier words</p></blockquote></body></html>",
            Attachments =
            [
                new FakeAttachment("figures.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", Encoding.ASCII.GetBytes("pretend spreadsheet bytes 0123456789")),
                new FakeAttachment("chart.png", "image/png", Encoding.ASCII.GetBytes("pretend png bytes, inline 0123456789"), Cid: "<chart@example.test>"),
                new FakeAttachment("figures.xlsx", "application/octet-stream", Encoding.ASCII.GetBytes("a second file of the same name")),
                new FakeAttachment(null, "message/rfc822", Encoding.ASCII.GetBytes("Subject: forwarded\r\n\r\nan attached message")),
                new FakeAttachment("photo.jpg", "image/jpeg", Big),
            ],
        };
        jmap.AddEmail(Me, Quarterly);
        jmap.AddEmail(Me, new FakeEmail
        {
            Id = "M-plain",
            MailboxIds = ["archive"],
            ReceivedAt = new DateTimeOffset(2025, 3, 15, 12, 0, 0, TimeSpan.Zero),
            From = (null, "noreply@example.test"),
            Subject = "Plain text only",
            Text = "Line one.\r\nLine two.",
        });
        jmap.AddEmail(Me, new FakeEmail
        {
            Id = "M-nested",
            MailboxIds = ["projects"],
            ReceivedAt = new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero),
            From = ("Eve", "eve@example.test"),
            Subject = "In a folder below Inbox",
            Text = "nested",
        });
        return jmap;
    }

    public static JmapSettings Settings(Action<JmapSettings>? configure = null)
    {
        var s = new JmapSettings { Server = FakeJmap.SessionUrl, Token = FakeJmap.Token };
        configure?.Invoke(s);
        return s;
    }

    public static async Task<(JmapSource Source, ISourceContext Context)> OpenAsync(FakeJmap jmap, Action<JmapSettings>? configure = null, string? stateRoot = null)
    {
        var source = new JmapSource(Settings(configure), () => jmap);
        ISourceContext context = stateRoot is null ? new TestSourceContext("jmap") : new FixedContext(stateRoot);
        await source.InitialiseAsync(context, CancellationToken.None);
        return (source, context);
    }

    /// <summary>The folder a message is filed in under a mailbox path, as the tree names it (local time, as the source does).</summary>
    public static string PathOf(string mailboxPath, DateTimeOffset received, string? sender, string? subject, int twin = 1)
    {
        var (year, month) = MailNames.Period(received);
        var name = MailNames.MessageFolder(received, sender, subject);
        return $"{mailboxPath}/{year}/{month}/{(twin == 1 ? name : MailNames.NumberedFolder(name, twin))}";
    }

    public static string QuarterlyPath(string mailbox = "Inbox") => PathOf(mailbox, Oct24, "Adele Vance", "Quarterly figures");

    public static async Task<List<VfsEntry>> ListAsync(ISource source, string path)
    {
        var list = new List<VfsEntry>();
        await foreach (var e in source.ListAsync(path, CancellationToken.None))
        {
            list.Add(e);
        }

        return list;
    }

    public static async Task<List<string>> NamesAsync(ISource source, string path) => [.. (await ListAsync(source, path)).Select(e => e.Name)];

    public static async Task<byte[]> ReadBytesAsync(ISource source, string path)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[file.Length];
        var read = await file.ReadFullyAsync(0, buffer, CancellationToken.None);
        return buffer[..read];
    }

    public static async Task<string> ReadAsync(ISource source, string path) => Encoding.UTF8.GetString(await ReadBytesAsync(source, path));
}

/// <summary>A host stand-in whose state and cache folders are given, so that a second source can start from the first's.</summary>
internal sealed class FixedContext(string root) : ISourceContext
{
    private readonly TestSourceContext _inner = new("jmap");

    public ILogger Logger => _inner.Logger;

    public Guid SourceId => _inner.SourceId;

    public string SourceName => "jmap";

    public string CacheDirectory => Directory.CreateDirectory(Path.Combine(root, "cache")).FullName;

    public string StateDirectory => Directory.CreateDirectory(Path.Combine(root, "state")).FullName;

    public ISecretStore Secrets => _inner.Secrets;

    public void ReportProgress(string message, double? fraction = null)
    {
    }

    public void ReportHealth(ComponentHealth health, string? detail = null)
    {
    }

    public Task<PromptResult> PromptAsync(PromptRequest request, CancellationToken ct) => Task.FromResult(PromptResult.Cancelled);
}

internal static class Dates
{
    public static string Local(DateTimeOffset d) => d.ToLocalTime().ToString("ddd d MMM yyyy HH:mm (UTCzzz)", CultureInfo.InvariantCulture);
}
