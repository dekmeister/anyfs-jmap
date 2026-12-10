using AnyFS.Sdk;

namespace AnyFS.Sources.Jmap;

/// <summary>A node of the tree: a folder (an account's, a mailbox, a year, a month) or a message's folder.</summary>
internal abstract class TreeNode(string name)
{
    public string Name { get; } = name;

    public abstract VfsEntry Entry { get; }
}

/// <summary>A folder. Children are looked up in either case (as Outlook's DirNode).</summary>
internal sealed class DirNode(string name, JMailbox? mailbox = null) : TreeNode(name)
{
    private readonly List<TreeNode> _children = [];
    private readonly Dictionary<string, TreeNode> _byName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The mailbox this is; null for an account's, a year's or a month's folder.</summary>
    public JMailbox? Mailbox => mailbox;

    public DateTimeOffset? Created { get; private set; }

    public DateTimeOffset? Modified { get; private set; }

    public IReadOnlyList<TreeNode> Children => _children;

    public override VfsEntry Entry => VfsEntry.Directory(Name, Modified, Created);

    public TreeNode? Child(string name) => _byName.TryGetValue(name, out var node) ? node : null;

    public void Add(TreeNode node)
    {
        _children.Add(node);
        _byName[node.Name] = node;
    }

    /// <summary>The year or month folder of this name, made when first needed.</summary>
    public DirNode GetOrAddPeriod(string name)
    {
        if (_byName.TryGetValue(name, out var existing) && existing is DirNode { Mailbox: null } period)
        {
            return period;
        }

        var dir = new DirNode(Unique(name, isFile: false));
        Add(dir);
        return dir;
    }

    /// <summary>Widens the folder's dates to take in a message's: a month is as new as its newest message.</summary>
    public void Touch(DateTimeOffset date)
    {
        if (Modified is null || date > Modified)
        {
            Modified = date;
        }

        if (Created is null || date < Created)
        {
            Created = date;
        }
    }

    /// <summary>The name, or the name numbered ("name (2)", "report (2).pdf") when a child has it already.</summary>
    public string Unique(string name, bool isFile)
    {
        if (!_byName.ContainsKey(name))
        {
            return name;
        }

        for (var n = 2; ; n++)
        {
            var candidate = isFile ? MailNames.NumberedFile(name, n) : MailNames.NumberedFolder(name, n);
            if (!_byName.ContainsKey(candidate))
            {
                return candidate;
            }
        }
    }
}

/// <summary>A message's folder: message.md, message.eml and its attachments folder inside, listed when it is opened.</summary>
internal sealed class MessageNode(string name, string accountId, JEmail email) : TreeNode(name)
{
    public string AccountId => accountId;

    public JEmail Email => email;

    /// <summary>Where its kept listing is found: "accountId/emailId".</summary>
    public string Key => accountId + "/" + email.Id;

    public override VfsEntry Entry => VfsEntry.Directory(Name, email.ReceivedAt, email.ReceivedAt);
}

/// <summary>
/// The tree a JMAP source serves (docs/spec.md 4.1), in the Outlook source's mail layout (its MailTree): the mailboxes as
/// folders nested by parent; under each, its messages by year and month (local time, from receivedAt), a folder each named
/// by date, sender and subject. With several accounts shown, a folder per account at the root holds its mailboxes; with one,
/// its mailboxes are the root's. Immutable: a sync builds a new tree from the index and the source swaps it in whole.
/// </summary>
internal sealed class MailTree
{
    private MailTree(DirNode root, long folders, long messages)
    {
        Root = root;
        FolderCount = folders;
        MessageCount = messages;
    }

    public DirNode Root { get; }

    /// <summary>The folders: accounts', mailboxes, years, months, messages'.</summary>
    public long FolderCount { get; }

    public long MessageCount { get; }

    /// <param name="accounts">The accounts shown, in the order of the setting.</param>
    /// <param name="perAccount">Whether each account has a folder of its own at the root (two or more shown).</param>
    /// <param name="showEmpty">Whether mailboxes with nothing in them are shown; else left out (as Outlook's are).</param>
    public static MailTree Build(IReadOnlyList<AccountIndex> accounts, bool perAccount, bool showEmpty)
    {
        var root = new DirNode("");
        foreach (var account in accounts)
        {
            lock (account.Gate)
            {
                var top = root;
                if (perAccount)
                {
                    top = new DirNode(root.Unique(MailNames.Folder(account.Name), isFile: false));
                    root.Add(top);
                }

                AddAccount(top, account, showEmpty);
            }
        }

        long folders = 0, messages = 0;
        Count(root, ref folders, ref messages);
        return new MailTree(root, folders, messages);
    }

    /// <summary>The node a path names and the segments left after it (inside a message's folder), or null when no node is on the way.</summary>
    public (TreeNode Node, ArraySegment<string> Inside)? Resolve(string normalizedPath)
    {
        var segments = VfsPath.Split(normalizedPath);
        TreeNode node = Root;
        var i = 0;
        for (; i < segments.Length; i++)
        {
            if (node is not DirNode dir)
            {
                break;
            }

            var next = dir.Child(segments[i]);
            if (next is null)
            {
                return null;
            }

            node = next;
        }

        return (node, new ArraySegment<string>(segments, i, segments.Length - i));
    }

    /// <summary>Every message's folder in the tree (a message in two mailboxes is two).</summary>
    public IEnumerable<MessageNode> Messages() => Walk(Root);

    private static IEnumerable<MessageNode> Walk(DirNode dir)
    {
        foreach (var child in dir.Children)
        {
            if (child is MessageNode m)
            {
                yield return m;
            }
            else if (child is DirNode sub)
            {
                foreach (var inner in Walk(sub))
                {
                    yield return inner;
                }
            }
        }
    }

    private static void AddAccount(DirNode top, AccountIndex account, bool showEmpty)
    {
        // a mailbox whose parent is not there (not shared with the account) is shown at the top
        var byParent = account.Mailboxes.Values
            .ToLookup(m => m.ParentId is { } p && account.Mailboxes.ContainsKey(p) && p != m.Id ? p : "");
        var inMailbox = new Dictionary<string, List<JEmail>>(StringComparer.Ordinal);
        foreach (var email in account.Emails.Values)
        {
            foreach (var id in email.MailboxIds)
            {
                if (!inMailbox.TryGetValue(id, out var list))
                {
                    inMailbox[id] = list = [];
                }

                list.Add(email);
            }
        }

        var placed = new HashSet<string>(StringComparer.Ordinal);
        AddMailboxes(top, byParent[""], byParent, inMailbox, account.AccountId, showEmpty, placed);

        // a loop of parents (which a server should not allow) leaves its mailboxes unplaced: they go at the top
        var left = account.Mailboxes.Values.Where(m => !placed.Contains(m.Id)).ToList();
        if (left.Count > 0)
        {
            AddMailboxes(top, left, byParent, inMailbox, account.AccountId, showEmpty, placed);
        }
    }

    private static void AddMailboxes(DirNode parent, IEnumerable<JMailbox> mailboxes, ILookup<string, JMailbox> byParent, Dictionary<string, List<JEmail>> inMailbox, string accountId, bool showEmpty, HashSet<string> placed)
    {
        foreach (var mailbox in mailboxes.OrderBy(m => m.SortOrder).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Id, StringComparer.Ordinal))
        {
            if (!placed.Add(mailbox.Id))
            {
                continue;
            }

            var dir = new DirNode(parent.Unique(MailNames.Folder(mailbox.Name), isFile: false), mailbox);
            if (inMailbox.TryGetValue(mailbox.Id, out var emails))
            {
                AddMessages(dir, emails, accountId);
            }

            AddMailboxes(dir, byParent[mailbox.Id], byParent, inMailbox, accountId, showEmpty, placed);
            if (showEmpty || dir.Children.Count > 0)
            {
                parent.Add(dir);
            }
        }
    }

    /// <summary>A mailbox's messages by year and month, in the order of their arrival (then id), so that twins number the same way every time.</summary>
    private static void AddMessages(DirNode dir, List<JEmail> emails, string accountId)
    {
        foreach (var email in emails.OrderBy(e => e.ReceivedAt).ThenBy(e => e.Id, StringComparer.Ordinal))
        {
            var (year, month) = MailNames.Period(email.ReceivedAt);
            var yearDir = dir.GetOrAddPeriod(year);
            var monthDir = month is null ? yearDir : yearDir.GetOrAddPeriod(month);
            var name = MailNames.MessageFolder(email.ReceivedAt, email.Sender, email.Subject);
            monthDir.Add(new MessageNode(monthDir.Unique(name, isFile: false), accountId, email));
            yearDir.Touch(email.ReceivedAt);
            monthDir.Touch(email.ReceivedAt);
        }
    }

    private static void Count(DirNode dir, ref long folders, ref long messages)
    {
        foreach (var child in dir.Children)
        {
            folders++;
            if (child is DirNode sub)
            {
                Count(sub, ref folders, ref messages);
            }
            else
            {
                messages++;
            }
        }
    }
}
