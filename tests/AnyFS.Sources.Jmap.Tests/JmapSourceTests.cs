using System.Text;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace AnyFS.Sources.Jmap.Tests;

/// <summary>The SDK's contract, on a message's Markdown.</summary>
[TestClass]
public sealed class JmapMarkdownContractTests : SourceContractTests
{
    protected override async Task<SourceContractSetup> SetUpAsync()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        var folder = Sample.QuarterlyPath();
        var file = folder + "/message.md";
        return new SourceContractSetup(source, folder, file, await Sample.ReadBytesAsync(source, file));
    }
}

/// <summary>The SDK's contract, on an attachment read through the spool.</summary>
[TestClass]
public sealed class JmapAttachmentContractTests : SourceContractTests
{
    protected override async Task<SourceContractSetup> SetUpAsync()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        var folder = Sample.QuarterlyPath() + "/attachments";
        return new SourceContractSetup(source, folder, folder + "/figures.xlsx", Encoding.ASCII.GetBytes("pretend spreadsheet bytes 0123456789"));
    }
}

/// <summary>The SDK's contract, on a large attachment read by ranges.</summary>
[TestClass]
public sealed class JmapRangedContractTests : SourceContractTests
{
    protected override async Task<SourceContractSetup> SetUpAsync()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        var folder = Sample.QuarterlyPath() + "/attachments";
        return new SourceContractSetup(source, folder, folder + "/photo.jpg", Sample.Big);
    }
}

[TestClass]
public sealed class JmapLayoutTests
{
    [TestMethod]
    public async Task MailboxesAreFoldersInTheirHierarchyAndEmptyOnesAreLeftOut()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        await using var _s = source;
        CollectionAssert.AreEqual(new[] { "Inbox", "Archive", "Work" }, (await Sample.NamesAsync(source, "")).ToArray());
        CollectionAssert.Contains(await Sample.NamesAsync(source, "Inbox"), "Projects");
        var nested = Sample.PathOf("Inbox/Projects", new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero), "Eve", "In a folder below Inbox");
        Assert.IsNotNull(await source.StatAsync(nested, CancellationToken.None));
    }

    [TestMethod]
    public async Task EmptyFoldersShowWhenAskedFor()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server(), s => s.ShowEmpty = true);
        await using var _s = source;
        CollectionAssert.Contains(await Sample.NamesAsync(source, ""), "Empty");
    }

    [TestMethod]
    public async Task AMessageFolderHoldsItsMarkdownItsEmlAndItsAttachments()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        await using var _s = source;
        var folder = Sample.QuarterlyPath();
        var entries = await Sample.ListAsync(source, folder);
        CollectionAssert.AreEqual(new[] { "message.md", "message.eml", "attachments" }, entries.Select(e => e.Name).ToArray());
        Assert.AreEqual(Sample.Quarterly.Raw.Length, entries[1].Length);
        Assert.IsTrue(entries[2].IsDirectory);
        CollectionAssert.AreEqual(
            new[] { "figures.xlsx", "chart.png", "figures (2).xlsx", "attachment 1.eml", "photo.jpg" },
            (await Sample.NamesAsync(source, folder + "/attachments")).ToArray());
    }

    [TestMethod]
    public async Task AMessageWithSeveralLabelsShowsInEachMailbox()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        await using var _s = source;
        var inInbox = await Sample.ReadAsync(source, Sample.QuarterlyPath("Inbox") + "/message.md");
        var inWork = await Sample.ReadAsync(source, Sample.QuarterlyPath("Work") + "/message.md");
        Assert.AreEqual(inInbox, inWork);
    }

    [TestMethod]
    public async Task EveryListedLengthIsTheLengthRead()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        await using var _s = source;
        async Task WalkAsync(string path)
        {
            foreach (var e in await Sample.ListAsync(source, path))
            {
                var child = path.Length == 0 ? e.Name : $"{path}/{e.Name}";
                if (e.IsDirectory)
                {
                    await WalkAsync(child);
                }
                else
                {
                    Assert.AreEqual(e.Length, (await Sample.ReadBytesAsync(source, child)).Length, child);
                }
            }
        }

        await WalkAsync("");
    }

    [TestMethod]
    public async Task LookupsIgnoreCase()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        await using var _s = source;
        Assert.IsNotNull(await source.StatAsync(Sample.QuarterlyPath().ToUpperInvariant() + "/MESSAGE.MD", CancellationToken.None));
        Assert.IsNull(await source.StatAsync("Inbox/nothing", CancellationToken.None));
        Assert.IsNull(await source.StatAsync(Sample.QuarterlyPath() + "/message.md/below", CancellationToken.None));
    }

    [TestMethod]
    public async Task WritingIsRefused()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        await using var _s = source;
        Assert.IsFalse(source.Capabilities.CanWrite);
        var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync(Sample.QuarterlyPath() + "/message.md", VfsOpenMode.CreateNew, CancellationToken.None));
        Assert.AreEqual(VfsError.NotSupported, ex.Error);
    }
}

[TestClass]
public sealed class JmapNamingTests
{
    [TestMethod]
    public async Task TwinsAreNumberedInTheOrderTheyCameAndAgainSoAfterARestart()
    {
        var jmap = Sample.Server();
        var when = new DateTimeOffset(2026, 5, 5, 8, 0, 0, TimeSpan.Zero);
        foreach (var id in new[] { "M-twin-b", "M-twin-a", "M-twin-c" })
        {
            jmap.AddEmail(Sample.Me, new FakeEmail { Id = id, MailboxIds = ["inbox"], ReceivedAt = when, From = ("Same", "same@example.test"), Subject = "Same", Text = id });
        }

        var root = Path.Combine(Path.GetTempPath(), "anyfs-jmap-tests", Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var _ in new[] { 1, 2 })
            {
                var (source, _) = await Sample.OpenAsync(jmap, stateRoot: root);
                await using var _s = source;
                for (var twin = 1; twin <= 3; twin++)
                {
                    var md = await Sample.ReadAsync(source, Sample.PathOf("Inbox", when, "Same", "Same", twin) + "/message.md");
                    StringAssert.Contains(md, new[] { "M-twin-a", "M-twin-b", "M-twin-c" }[twin - 1]);
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task LongSubjectsInvalidCharactersAndMissingFieldsMakeSafeNames()
    {
        var jmap = Sample.Server();
        var when = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var longSubject = string.Concat(Enumerable.Repeat("very long subject ", 20)) + "é😀";
        jmap.AddEmail(Sample.Me, new FakeEmail { MailboxIds = ["inbox"], ReceivedAt = when, From = ("A:B", "ab@example.test"), Subject = longSubject, Text = "x" });
        jmap.AddEmail(Sample.Me, new FakeEmail { MailboxIds = ["inbox"], ReceivedAt = when.AddDays(1), Subject = "Re: <what?> \"now\" | a/b\\c *\r\nnext line", Text = "x" });
        jmap.AddEmail(Sample.Me, new FakeEmail { MailboxIds = ["inbox"], ReceivedAt = when.AddDays(2), Text = "x" });
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        var (year, month) = MailNames.Period(when);
        var names = await Sample.NamesAsync(source, $"Inbox/{year}/{month}");
        Assert.AreEqual(3, names.Count);
        foreach (var name in names)
        {
            Assert.IsTrue(name.Length <= MailNames.MaxFolderName, name);
            Assert.AreEqual(-1, name.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*', '\r', '\n']), name);
            Assert.IsFalse(name.EndsWith('.') || name.EndsWith(' '), name);
        }

        Assert.IsTrue(names.Any(n => n.Contains("A_B - very long subject", StringComparison.Ordinal)));
        Assert.IsTrue(names.Any(n => n.EndsWith("Re_ _what__ _now_ _ a_b_c _ next line", StringComparison.Ordinal)));
        Assert.IsTrue(names.Any(n => n.EndsWith($"{MailNames.NoSender} - {MailNames.NoSubject}", StringComparison.Ordinal)));
    }

    /// <summary>MailNames is mirrored from the Outlook source (docs/spec.md 4.3): these are what that code makes of these inputs.</summary>
    [TestMethod]
    public void MailNamesMakeWhatTheOutlookSourceMakes()
    {
        Assert.AreEqual("a_b_c", MailNames.Folder("a:b?c"));
        Assert.AreEqual("trailing", MailNames.Folder("trailing. . "));
        Assert.AreEqual("_", MailNames.Folder("..."));
        Assert.AreEqual("report (2).pdf", MailNames.NumberedFile("report.pdf", 2));
        Assert.AreEqual("name (3)", MailNames.NumberedFolder("name", 3));
        Assert.AreEqual(".bashrc (2)", MailNames.NumberedFile(".bashrc", 2));
        var cut = MailNames.Folder(new string('x', 119) + "😀tail");
        Assert.AreEqual(new string('x', 119), cut, "the cut never leaves half of a surrogate pair");
        var file = MailNames.FileName(new string('y', 200) + ".docx");
        Assert.IsTrue(file.EndsWith(".docx", StringComparison.Ordinal) && file.Length <= MailNames.MaxFileName);
        Assert.AreEqual(("undated", (string?)null), MailNames.Period(null));
        var local = new DateTimeOffset(2026, 10, 24, 10, 57, 29, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 10, 24)));
        Assert.AreEqual("2026-10-24 105729 - Adele Vance - Quarterly figures", MailNames.MessageFolder(local, "Adele Vance", "Quarterly figures"));
        Assert.AreEqual("undated - (no sender) - (no subject)", MailNames.MessageFolder(null, " ", null));
    }
}

[TestClass]
public sealed class JmapMarkdownTests
{
    [TestMethod]
    public async Task TheHeaderBlockIsOutlooksAndTheBodyIsConverted()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        await using var _s = source;
        var md = await Sample.ReadAsync(source, Sample.QuarterlyPath() + "/message.md");
        var expected = "# Quarterly figures\n\n"
            + "**From:** Adele Vance <adele@example.test>  \n"
            + "**To:** Bob Builder <bob@example.test>; carol@example.test  \n"
            + "**Cc:** Dee <dee@example.test>  \n"
            + $"**Date:** {Dates.Local(Sample.Oct24)}  \n"
            + $"**Sent:** {Dates.Local(Sample.Oct24.AddMinutes(-5))}  \n"
            + "**Importance:** high  \n"
            + "**Attachments:** [figures.xlsx](attachments/figures.xlsx) (36 bytes), [chart.png](attachments/chart.png) (36 bytes), "
            + "[figures (2).xlsx](attachments/figures%20%282%29.xlsx) (30 bytes), [attachment 1.eml](attachments/attachment%201.eml) (a message), "
            + "[photo.jpg](attachments/photo.jpg) (1 MB)  \n"
            + "\n---\n\n";
        Assert.IsTrue(md.StartsWith(expected, StringComparison.Ordinal), md);
        var body = md[expected.Length..];
        StringAssert.Contains(body, "Hello **team**,");
        StringAssert.Contains(body, "Revenue up");
        StringAssert.Contains(body, "![chart](attachments/chart.png)");
        StringAssert.Contains(body, "> earlier words");
        Assert.IsFalse(body.Contains("color:red", StringComparison.Ordinal), "styles are dropped");
        Assert.IsFalse(body.Contains("track.example.test", StringComparison.Ordinal), "tracking pixels are dropped");
        Assert.IsFalse(body.Contains('|'), "a mail's layout table is not a Markdown table");
    }

    [TestMethod]
    public async Task PlainTextIsKeptAsItIs()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        await using var _s = source;
        var md = await Sample.ReadAsync(source, Sample.PathOf("Archive", new DateTimeOffset(2025, 3, 15, 12, 0, 0, TimeSpan.Zero), "noreply@example.test", "Plain text only") + "/message.md");
        StringAssert.Contains(md, "**From:** noreply@example.test  \n");
        Assert.IsFalse(md.Contains("**Sent:**", StringComparison.Ordinal));
        Assert.IsTrue(md.EndsWith("\n---\n\nLine one.\nLine two.\n", StringComparison.Ordinal), md);
    }

    [TestMethod]
    public async Task ADraftShowsItsBccAndSaysItWasNeverSentAndATruncatedBodySaysSo()
    {
        var jmap = Sample.Server();
        var when = new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero);
        jmap.AddEmail(Sample.Me, new FakeEmail
        {
            MailboxIds = ["inbox"], ReceivedAt = when, From = ("Me", "tester@example.test"), Bcc = [(null, "hidden@example.test")],
            Subject = "Unsent", Keywords = ["$draft", "$seen"], Text = "draft text", TruncateBody = true,
        });
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        var md = await Sample.ReadAsync(source, Sample.PathOf("Inbox", when, "Me", "Unsent") + "/message.md");
        StringAssert.Contains(md, "**Bcc:** hidden@example.test  \n");
        StringAssert.Contains(md, "**Status:** draft, never sent  \n");
        StringAssert.Contains(md, MessageMarkdown.Truncated);
    }

    [TestMethod]
    public void ImportanceComesFromEitherHeader()
    {
        Assert.AreEqual("high", MessageMarkdown.Importance(" High ", null));
        Assert.AreEqual("low", MessageMarkdown.Importance(null, "5 (Lowest)"));
        Assert.AreEqual("high", MessageMarkdown.Importance("normal", "1"));
        Assert.IsNull(MessageMarkdown.Importance("normal", "3"));
    }
}

[TestClass]
public sealed class JmapBlobTests
{
    [TestMethod]
    public async Task TheEmlIsTheRawMessage()
    {
        var (source, _) = await Sample.OpenAsync(Sample.Server());
        await using var _s = source;
        CollectionAssert.AreEqual(Sample.Quarterly.Raw, await Sample.ReadBytesAsync(source, Sample.QuarterlyPath() + "/message.eml"));
    }

    [TestMethod]
    public async Task ALargeFileIsReadByRangesWhereTheServerTakesThem()
    {
        var jmap = Sample.Server();
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        await using var file = await source.OpenAsync(Sample.QuarterlyPath() + "/attachments/photo.jpg", VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[1000];
        var read = await file.ReadFullyAsync(700_000, buffer, CancellationToken.None);
        Assert.AreEqual(1000, read);
        CollectionAssert.AreEqual(Sample.Big[700_000..701_000], buffer);
        Assert.IsTrue(source.Ranges);
    }

    [TestMethod]
    public async Task ALargeFileIsSpooledWhereTheServerTakesNoRanges()
    {
        var jmap = Sample.Server();
        jmap.AcceptRanges = false;
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        CollectionAssert.AreEqual(Sample.Big, await Sample.ReadBytesAsync(source, Sample.QuarterlyPath() + "/attachments/photo.jpg"));
        Assert.IsFalse(source.Ranges);
    }

    [TestMethod]
    public async Task AttachmentsOpenAfterARestartWithoutTheMessageBeingReadAgain()
    {
        var jmap = Sample.Server();
        var root = Path.Combine(Path.GetTempPath(), "anyfs-jmap-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var (first, _) = await Sample.OpenAsync(jmap, stateRoot: root);
            await Sample.ListAsync(first, Sample.QuarterlyPath() + "/attachments");
            await first.DisposeAsync();

            jmap.Methods.Clear();
            var (second, _) = await Sample.OpenAsync(jmap, stateRoot: root);
            await using var _s = second;
            await second.SyncNowAsync(CancellationToken.None);
            jmap.Methods.Clear();
            var entries = await Sample.ListAsync(second, Sample.QuarterlyPath());
            Assert.AreEqual(3, entries.Count);
            CollectionAssert.AreEqual("pretend spreadsheet bytes 0123456789"u8.ToArray(), await Sample.ReadBytesAsync(second, Sample.QuarterlyPath() + "/attachments/figures.xlsx"));
            Assert.AreEqual(0, jmap.Methods.Count, "nothing but the download was asked: " + string.Join(", ", jmap.Methods));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

[TestClass]
public sealed class JmapSyncTests
{
    [TestMethod]
    public async Task NewMailShowsAfterASyncAndGoneMailGoes()
    {
        var jmap = Sample.Server();
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        var when = new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);
        var path = Sample.PathOf("Inbox", when, "Frank", "Just arrived");
        Assert.IsNull(await source.StatAsync(path, CancellationToken.None));

        jmap.AddEmail(Sample.Me, new FakeEmail { Id = "M-new", MailboxIds = ["inbox"], ReceivedAt = when, From = ("Frank", "frank@example.test"), Subject = "Just arrived", Text = "hi" });
        jmap.Methods.Clear();
        await source.SyncNowAsync(CancellationToken.None);
        Assert.IsNotNull(await source.StatAsync(path, CancellationToken.None));
        Assert.IsFalse(jmap.Methods.Contains("Email/query"), "a sync asks for changes, not for everything");

        jmap.DestroyEmail(Sample.Me, "M-new");
        await source.SyncNowAsync(CancellationToken.None);
        Assert.IsNull(await source.StatAsync(path, CancellationToken.None));
    }

    [TestMethod]
    public async Task ALabelAddedAndTakenAwayMovesTheMessage()
    {
        var jmap = Sample.Server();
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        jmap.UpdateEmail(Sample.Me, "M-quarterly", e => { e.MailboxIds.Remove("work"); e.MailboxIds.Add("archive"); });
        await source.SyncNowAsync(CancellationToken.None);
        Assert.IsNull(await source.StatAsync(Sample.QuarterlyPath("Work"), CancellationToken.None));
        Assert.IsNotNull(await source.StatAsync(Sample.QuarterlyPath("Archive"), CancellationToken.None));
        Assert.IsNotNull(await source.StatAsync(Sample.QuarterlyPath("Inbox"), CancellationToken.None));
        Assert.IsFalse((await Sample.NamesAsync(source, "")).Contains("Work"), "Work is empty now, so not shown");
    }

    [TestMethod]
    public async Task AMessageReadOrFlaggedChangesNothingShown()
    {
        var jmap = Sample.Server();
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        await Sample.NamesAsync(source, "");
        var before = source.Tree;
        jmap.UpdateEmail(Sample.Me, "M-quarterly", e => { e.Keywords.Add("$seen"); e.Keywords.Add("$flagged"); });
        await source.SyncNowAsync(CancellationToken.None);
        Assert.AreSame(before, source.Tree, "the tree was not rebuilt");
    }

    [TestMethod]
    public async Task ManyChangesComeInSeveralRounds()
    {
        var jmap = Sample.Server();
        jmap.MaxObjectsInGet = 3;
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        var when = new DateTimeOffset(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 10; i++)
        {
            jmap.AddEmail(Sample.Me, new FakeEmail { MailboxIds = ["inbox"], ReceivedAt = when.AddMinutes(i), From = ("Bulk", "bulk@example.test"), Subject = $"Bulk {i}", Text = "x" });
        }

        await source.SyncNowAsync(CancellationToken.None);
        var (year, month) = MailNames.Period(when);
        Assert.AreEqual(10, (await Sample.NamesAsync(source, $"Inbox/{year}/{month}")).Count(n => n.Contains("Bulk", StringComparison.Ordinal)));
        Assert.AreEqual(0, jmap.Violations.Count, string.Join("; ", jmap.Violations));
    }

    [TestMethod]
    public async Task WhereTheServerCannotSayWhatChangedTheAccountIsReadWhole()
    {
        var jmap = Sample.Server();
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        jmap.DestroyEmail(Sample.Me, "M-plain");
        jmap.ForgetHistory();
        jmap.Methods.Clear();
        await source.SyncNowAsync(CancellationToken.None);
        Assert.IsTrue(jmap.Methods.Contains("Email/query"), "read whole");
        Assert.IsFalse((await Sample.NamesAsync(source, "")).Contains("Archive"));
    }

    [TestMethod]
    public async Task ARestartServesTheKeptTreeAtOnceAndAsksOnlyForChanges()
    {
        var jmap = Sample.Server();
        var root = Path.Combine(Path.GetTempPath(), "anyfs-jmap-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var (first, _) = await Sample.OpenAsync(jmap, stateRoot: root);
            await Sample.NamesAsync(first, "");
            await first.DisposeAsync();

            jmap.Methods.Clear();
            jmap.AddEmail(Sample.Me, new FakeEmail { MailboxIds = ["archive"], ReceivedAt = new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero), From = ("G", "g@example.test"), Subject = "While stopped", Text = "x" });
            var (second, _) = await Sample.OpenAsync(jmap, stateRoot: root);
            await using var _s = second;
            Assert.IsNotNull(second.Tree, "the kept tree is served from the start");
            await second.SyncNowAsync(CancellationToken.None);
            Assert.IsFalse(jmap.Methods.Contains("Email/query"), "only changes were asked for: " + string.Join(", ", jmap.Methods));
            Assert.IsNotNull(await second.StatAsync(Sample.PathOf("Archive", new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero), "G", "While stopped"), CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CountingListsEveryMessageAndEndsComplete()
    {
        var jmap = Sample.Server();
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        await Sample.NamesAsync(source, "");
        Assert.AreEqual(EnumerationState.Unknown, source.Counters.State);
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State);

        // Quarterly in Inbox and Work: 2 + 5 attachments each; Plain and Nested: 2 each
        Assert.AreEqual(18, source.Counters.FilesKnown);
    }
}

[TestClass]
public sealed class JmapLimitTests
{
    [TestMethod]
    public async Task NoRequestPassesTheServersLimits()
    {
        var jmap = Sample.Server();
        jmap.MaxCallsInRequest = 4;
        jmap.MaxObjectsInGet = 5;
        jmap.MaxConcurrentRequests = 2;
        jmap.QueryCap = 3;
        for (var i = 0; i < 23; i++)
        {
            jmap.AddEmail(Sample.Me, new FakeEmail { MailboxIds = ["archive"], ReceivedAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).AddHours(i), From = ("Many", "many@example.test"), Subject = $"Many {i}", Text = "x" });
        }

        var (source, _) = await Sample.OpenAsync(jmap, s => s.Concurrency = 8);
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(26, source.Tree!.Messages().Select(m => m.Key).Distinct().Count());
        Assert.AreEqual(0, jmap.Violations.Count, string.Join("; ", jmap.Violations));
        Assert.IsTrue(jmap.MaxSeenConcurrent <= 2, $"{jmap.MaxSeenConcurrent} requests at once");
    }

    [TestMethod]
    public async Task ALimitTheServerSaysWasPassedIsLoweredAndTheRequestTriedAgain()
    {
        var jmap = Sample.Server();
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        jmap.AddEmail(Sample.Me, new FakeEmail { MailboxIds = ["inbox"], ReceivedAt = DateTimeOffset.UtcNow, From = ("L", "l@example.test"), Subject = "after a limit", Text = "x" });
        jmap.NextLimitProblem = "maxCallsInRequest";
        await source.SyncNowAsync(CancellationToken.None);
        Assert.AreEqual(4, source.Tree!.Messages().Select(m => m.Key).Distinct().Count());
    }

    [TestMethod]
    public async Task A429IsWaitedOutAndTriedAgain()
    {
        var jmap = Sample.Server();
        jmap.NextStatuses.Enqueue(System.Net.HttpStatusCode.TooManyRequests);
        jmap.NextStatuses.Enqueue(System.Net.HttpStatusCode.ServiceUnavailable);
        jmap.RetryAfterSeconds = 0;
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        CollectionAssert.Contains(await Sample.NamesAsync(source, ""), "Inbox");
    }

    [TestMethod]
    public async Task OnlyReadingMethodsAreEverSent()
    {
        var jmap = Sample.Server();
        var (source, _) = await Sample.OpenAsync(jmap);
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);
        await source.SyncNowAsync(CancellationToken.None);
        foreach (var method in jmap.Methods.Distinct())
        {
            CollectionAssert.Contains(FakeJmap.ReadMethods, method);
        }
    }
}

[TestClass]
public sealed class JmapAccountTests
{
    private static FakeJmap TwoAccounts()
    {
        var jmap = Sample.Server();
        jmap.Accounts.Add(new FakeAccount(Sample.Shared, "shared@example.test", personal: false));
        jmap.AddMailbox(Sample.Shared, FakeJmap.Mailbox("s-inbox", "Inbox", role: "inbox"));
        jmap.AddEmail(Sample.Shared, new FakeEmail { MailboxIds = ["s-inbox"], ReceivedAt = new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero), From = ("Team", "team@example.test"), Subject = "Shared mail", Text = "x" });
        return jmap;
    }

    [TestMethod]
    public async Task OneAccountIsTheRootAsOutlooksMailboxIs()
    {
        var (source, _) = await Sample.OpenAsync(TwoAccounts());
        await using var _s = source;
        CollectionAssert.AreEqual(new[] { "Inbox", "Archive", "Work" }, (await Sample.NamesAsync(source, "")).ToArray());
    }

    [TestMethod]
    public async Task EveryAccountIsAFolderOfItsOwn()
    {
        var (source, _) = await Sample.OpenAsync(TwoAccounts(), s => s.Accounts = "*");
        await using var _s = source;
        CollectionAssert.AreEqual(new[] { "tester@example.test", "shared@example.test" }, (await Sample.NamesAsync(source, "")).ToArray());
        Assert.IsNotNull(await source.StatAsync(Sample.PathOf("shared@example.test/Inbox", new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero), "Team", "Shared mail") + "/message.md", CancellationToken.None));
    }

    [TestMethod]
    public async Task AnAccountNamedAloneIsTheRoot()
    {
        var (source, _) = await Sample.OpenAsync(TwoAccounts(), s => s.Accounts = "shared@example.test");
        await using var _s = source;
        CollectionAssert.AreEqual(new[] { "Inbox" }, (await Sample.NamesAsync(source, "")).ToArray());
    }

    [TestMethod]
    public async Task AnAccountTheSessionDoesNotHaveFailsTheStartForGood()
    {
        var source = new JmapSource(Sample.Settings(s => s.Accounts = "nobody@example.test"), TwoAccounts);
        await using var _s = source;
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(new TestSourceContext("jmap"), CancellationToken.None));
        Assert.IsTrue(ex.Permanent);
        StringAssert.Contains(ex.Message, "shared@example.test");
    }
}

[TestClass]
public sealed class JmapSessionTests
{
    [TestMethod]
    public async Task ARefusedTokenFailsTheStartForGood()
    {
        var source = new JmapSource(Sample.Settings(s => s.Token = "wrong"), Sample.Server);
        await using var _s = source;
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(new TestSourceContext("jmap"), CancellationToken.None));
        Assert.IsTrue(ex.Permanent);
        StringAssert.Contains(ex.Message, "401");
    }

    [TestMethod]
    public async Task ABareHostIsAskedAtItsWellKnownAddressAndTheTokenFollowsItsRedirect()
    {
        var jmap = Sample.Server();
        var (source, _) = await Sample.OpenAsync(jmap, s => s.Server = FakeJmap.BareHost);
        await using var _s = source;
        CollectionAssert.Contains(await Sample.NamesAsync(source, ""), "Inbox");
        Assert.IsTrue(jmap.Requests.Any(r => r.Contains("jmap.test/.well-known/jmap", StringComparison.Ordinal)));
        Assert.AreEqual(0, jmap.Violations.Count, string.Join("; ", jmap.Violations));
    }

    [TestMethod]
    public async Task ASessionAddressThatRedirectsToAnotherSiteIsRefused()
    {
        var jmap = Sample.Server();
        jmap.SessionRedirect = "https://elsewhere.example.org/jmap/session";
        var source = new JmapSource(Sample.Settings(), () => jmap);
        await using var _s = source;
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(new TestSourceContext("jmap"), CancellationToken.None));
        StringAssert.Contains(ex.Message, "elsewhere.example.org");
        Assert.AreEqual(0, jmap.Violations.Count, string.Join("; ", jmap.Violations));
    }

    [TestMethod]
    public void TheTokenGoesOnlyOverHttpsToTheSameSite()
    {
        var origin = new Uri("https://api.fastmail.test/jmap/session");
        Assert.IsTrue(JmapClient.MaySendToken(new Uri("https://www.fastmail.test/x"), origin, allowOtherSite: false));
        Assert.IsFalse(JmapClient.MaySendToken(new Uri("https://cdn.example.org/x"), origin, allowOtherSite: false));
        Assert.IsTrue(JmapClient.MaySendToken(new Uri("https://cdn.example.org/x"), origin, allowOtherSite: true));
        Assert.IsFalse(JmapClient.MaySendToken(new Uri("http://api.fastmail.test/x"), origin, allowOtherSite: true));
        var local = new Uri("http://192.168.1.5:8080/.well-known/jmap");
        Assert.IsTrue(JmapClient.MaySendToken(new Uri("http://192.168.1.5:8080/jmap/api"), local, allowOtherSite: false));
        Assert.IsFalse(JmapClient.MaySendToken(new Uri("http://192.168.1.6:8080/jmap/api"), local, allowOtherSite: false));
    }

    [TestMethod]
    public void ADownloadHostTheSessionNamesGetsTheTokenOverHttpsOnly()
    {
        var session = new Uri("https://api.fastmail.test/jmap/session");
        var download = new Uri("https://www.fastmailusercontent.test/jmap/download/a/b/c");
        Assert.IsFalse(JmapClient.MaySendToken(download, session, allowOtherSite: false), "judged by the session's site it would not");
        Assert.IsTrue(JmapClient.MaySendToken(download, JmapClient.DownloadOrigin(download, session), allowOtherSite: false));

        var local = new Uri("http://192.168.1.5:8080/jmap/session");
        var other = new Uri("http://192.168.1.6:8080/jmap/download/a/b/c");
        Assert.IsFalse(JmapClient.MaySendToken(other, JmapClient.DownloadOrigin(other, local), allowOtherSite: false), "plain http stays on the session's host");
    }

    [TestMethod]
    public void AFastmailShapedSessionIsRead()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fastmail-session.json"));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var session = JmapSession.From(doc.RootElement, new Uri(JmapSettings.FastmailSession))!;
        Assert.AreEqual("https://api.fastmail.com/jmap/api/", session.ApiUrl.AbsoluteUri);
        Assert.AreEqual("u1234abcd", session.PrimaryMailAccount);
        Assert.AreEqual(2, session.Accounts.Count(a => a.HasMail));
        Assert.IsTrue(session.Accounts.First(a => a.Id == "u1234abcd").IsReadOnly);
        Assert.AreEqual(4, session.Limits.MaxConcurrentRequests);
        Assert.AreEqual(50, session.Limits.MaxCallsInRequest);
        Assert.AreEqual(4096, session.Limits.MaxObjectsInGet);
        Assert.AreEqual(
            "https://www.fastmailusercontent.com/jmap/download/u1234abcd/Gabc%2Fdef/message.eml?type=message%2Frfc822&u=u1234abcd",
            session.Download("u1234abcd", "Gabc/def", "message/rfc822", "message.eml").AbsoluteUri);
    }
}

[TestClass]
public sealed class JmapPluginTests
{
    [TestMethod]
    public void SettingsAreCheckedAndTidied()
    {
        var plugin = new JmapPlugin();
        Assert.AreEqual(0, plugin.Validate(Sample.Settings()).Count());
        Assert.IsTrue(plugin.Validate(Sample.Settings(s => s.Server = "ftp://x")).Any(m => m.Property == nameof(JmapSettings.Server)));
        Assert.IsTrue(plugin.Validate(Sample.Settings(s => s.Server = "http://mail.example.org/jmap")).Any(m => m.Property == nameof(JmapSettings.Server)));
        Assert.AreEqual(0, plugin.Validate(Sample.Settings(s => s.Server = "http://localhost:8080/jmap/session")).Count());
        Assert.IsTrue(plugin.Validate(Sample.Settings(s => s.Token = " ")).Any(m => m.Property == nameof(JmapSettings.Token)));
        Assert.AreEqual("https://mail.example.org/.well-known/jmap", JmapSettings.Tidy("mail.example.org").Url!.AbsoluteUri);
        Assert.IsTrue(JmapSettings.Tidy("mail.example.org").BareHost);
        Assert.IsFalse(JmapSettings.Tidy(JmapSettings.FastmailSession).BareHost);
        Assert.AreEqual("fastmail.com", plugin.SuggestName(new JmapSettings()));
        Assert.AreEqual("shared@example.test", plugin.SuggestName(Sample.Settings(s => s.Accounts = "shared@example.test")));

        var messy = new JmapSettings { Server = "  mail.example.org ", Token = " t ", Accounts = " a ,b,  " };
        plugin.NormaliseSettings(messy);
        Assert.AreEqual("https://mail.example.org", messy.Server);
        Assert.AreEqual("t", messy.Token);
        Assert.AreEqual("a, b", messy.Accounts);
    }

    [TestMethod]
    [DataRow("mail.example.org", "https://mail.example.org/.well-known/jmap", true)]
    [DataRow("http://localhost:8080", "http://localhost:8080/.well-known/jmap", true)]
    [DataRow("https://user:pw@mail.example.org:8443/", "https://mail.example.org:8443/.well-known/jmap", true)]
    [DataRow("https://mail.example.org:443/#top", "https://mail.example.org/.well-known/jmap", true)]
    [DataRow("[fd00::5]:8443", "https://[fd00::5]:8443/.well-known/jmap", true)]
    [DataRow("https://mail.example.org/?a=1", "https://mail.example.org/?a=1", false)]
    [DataRow("https://mail.example.org/jmap/session#top", "https://mail.example.org/jmap/session", false)]
    public void TheServerIsTidied(string given, string tidied, bool bareHost)
    {
        var (url, bare) = JmapSettings.Tidy(given);
        Assert.AreEqual(tidied, url!.AbsoluteUri);
        Assert.AreEqual(bareHost, bare);
    }

    [TestMethod]
    public async Task TestCountsAndWarnsOfAWritableToken()
    {
        var jmap = Sample.Server();
        jmap.Accounts[0] = new FakeAccount(Sample.Me, "tester@example.test", readOnly: false);
        foreach (var m in Sample.Server().Account(Sample.Me).Mailboxes)
        {
            jmap.Accounts[0].Mailboxes[m.Key] = m.Value;
        }

        var result = await JmapPlugin.TestAsync(Sample.Settings(), new Progress<string>(), jmap, CancellationToken.None);
        Assert.IsTrue(result.Success, result.Message);
        StringAssert.Contains(result.Message, "5 mailboxes");
        StringAssert.Contains(result.Message, "Read-only access");
    }

    [TestMethod]
    public async Task TestSaysWhenTheTokenIsRefused()
    {
        var result = await JmapPlugin.TestAsync(Sample.Settings(s => s.Token = "wrong"), new Progress<string>(), Sample.Server(), CancellationToken.None);
        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Message, "401");
    }
}

/// <summary>Nothing from a real mailbox is ever committed: every address in the tests and fixtures is an invented one.</summary>
[TestClass]
public sealed class JmapFixturePrivacyTests
{
    [TestMethod]
    public void EveryAddressInTheTestsIsInvented()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "AnyFS.Sources.Jmap.Tests.csproj")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.IsNotNull(dir, "the tests' own folder");
        var allowed = new[] { "example.test", "example.com", "example.org", "jmap.test" };
        var address = new System.Text.RegularExpressions.Regex(@"[A-Za-z0-9._%+-]+@([A-Za-z0-9-]+\.)+[A-Za-z]{2,}");
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            foreach (System.Text.RegularExpressions.Match m in address.Matches(File.ReadAllText(file)))
            {
                var domain = m.Value[(m.Value.IndexOf('@') + 1)..].ToLowerInvariant();
                if (!allowed.Any(a => domain == a || domain.EndsWith("." + a, StringComparison.Ordinal)))
                {
                    found.Add($"{Path.GetFileName(file)}: {m.Value}");
                }
            }
        }

        Assert.AreEqual(0, found.Count, string.Join("; ", found));
    }
}
