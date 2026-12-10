using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AnyFS.Sources.Jmap.Tests;

/// <summary>
/// Against Fastmail, only when a token is given: <c>JMAP_FASTMAIL_TOKEN=… dotnet test --filter FastmailLiveTests</c>
/// (a read-only token, as the README says; <c>JMAP_LIVE_SESSION</c> points it at another server's session address).
/// Structure only (docs/spec.md 11.3): it writes counts, numbers and yes/no to the test output, never a path (paths hold
/// subjects and names), never a name or any content, and keeps nothing of the mailbox: the source's state and cache are in a
/// folder of its own, deleted at the end.
/// </summary>
[TestClass]
public sealed class FastmailLiveTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(900_000, CooperativeCancellation = true)]
    public async Task TheMailboxHasTheShapeTheSourceShows()
    {
        var token = Environment.GetEnvironmentVariable("JMAP_FASTMAIL_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            Assert.Inconclusive("JMAP_FASTMAIL_TOKEN is not set");
        }

        var settings = new JmapSettings
        {
            Server = Environment.GetEnvironmentVariable("JMAP_LIVE_SESSION") is { Length: > 0 } other ? other : JmapSettings.FastmailSession,
            Token = token,
        };
        var ct = TestContext.CancellationToken;

        var test = await JmapPlugin.TestAsync(settings, new Progress<string>(), handler: null, ct);
        Assert.IsTrue(test.Success, "Test did not pass (its message is not shown: it names accounts)");

        var root = Path.Combine(Path.GetTempPath(), "anyfs-jmap-live", Guid.NewGuid().ToString("N"));
        try
        {
            await using var source = new JmapSource(settings);
            await source.InitialiseAsync(new FixedContext(root), ct);
            var started = DateTime.UtcNow;
            var top = await Sample.ListAsync(source, "");
            TestContext.WriteLine($"read the index in {(DateTime.UtcNow - started).TotalSeconds:F1} s");
            Assert.IsTrue(top.Count > 0, "the root lists nothing");
            Assert.IsTrue(top.All(e => e.IsDirectory), "the root holds folders only");

            var tree = source.Tree!;
            TestContext.WriteLine($"{top.Count} top-level folders, {tree.FolderCount:N0} folders, {tree.MessageCount:N0} message folders");

            // down the first mailbox with mail to a month, then into its newest message's folder
            var message = tree.Messages().MaxBy(m => m.Email.ReceivedAt);
            Assert.IsNotNull(message, "no message anywhere");
            var path = FindPath(tree.Root, message!, "") ?? throw new AssertFailedException("the newest message's folder is not in the tree");
            var segments = VfsPath.Split(path);
            Assert.IsTrue(segments.Length >= 4, "mailbox/year/month/message");
            Assert.AreEqual(4, segments[^3].Length, "a year folder");
            Assert.AreEqual(2, segments[^2].Length, "a month folder");

            var month = string.Join('/', segments[..^1]);
            var siblings = await Sample.ListAsync(source, month);
            Assert.IsTrue(siblings.All(e => e.IsDirectory && e.Name.Length <= MailNames.MaxFolderName), "message folders, named within the limit");

            var entries = await Sample.ListAsync(source, path);
            Assert.AreEqual("message.md", entries[0].Name);
            Assert.AreEqual("message.eml", entries[1].Name);
            foreach (var file in entries.Where(e => !e.IsDirectory))
            {
                var read = (await Sample.ReadBytesAsync(source, $"{path}/{file.Name}")).Length;
                Assert.AreEqual(file.Length, read, "a read is its listed length");
            }

            var attachments = entries.FirstOrDefault(e => e.IsDirectory);
            if (attachments is not null)
            {
                foreach (var file in (await Sample.ListAsync(source, $"{path}/{attachments.Name}")).Take(3))
                {
                    Assert.AreEqual(file.Length, (await Sample.ReadBytesAsync(source, $"{path}/{attachments.Name}/{file.Name}")).Length, "an attachment's read is its listed length");
                }
            }

            var before = DateTime.UtcNow;
            await source.SyncNowAsync(ct);
            TestContext.WriteLine($"a sync took {(DateTime.UtcNow - before).TotalSeconds:F2} s; ranged downloads: {source.Ranges?.ToString() ?? "not asked"}; attachments folder: {attachments is not null}");
        }
        catch (Exception ex) when (ex is not AssertFailedException and not AssertInconclusiveException and not OperationCanceledException)
        {
            // what the source throws may name a path, and a path holds a subject: only the kind of failure is told
            throw new AssertFailedException($"failed with {ex.GetType().Name}{(ex is VfsException v ? $" ({v.Error})" : "")} (its message is not shown: it may name a message)");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static string? FindPath(DirNode dir, MessageNode target, string path)
    {
        foreach (var child in dir.Children)
        {
            var at = path.Length == 0 ? child.Name : $"{path}/{child.Name}";
            if (ReferenceEquals(child, target))
            {
                return at;
            }

            if (child is DirNode sub && FindPath(sub, target, at) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
