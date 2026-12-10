# AnyFS JMAP source (plugin)

A third-party [AnyFS](https://github.com/fiddyschmitt/AnyFS) source plugin that shows the mail on a JMAP server
(RFC 8620, RFC 8621) as files, read-only, signed in with an API token. Fastmail is the server it is made for first;
it keeps to the standard, so Stalwart, Cyrus and other JMAP servers work too.

The layout is the Outlook source's, so moving between an Outlook source and a JMAP source shows the same shape:

```
Inbox/2026/10/2026-10-24 105729 - Adele Vance - Quarterly figures/
  message.md          the message as Markdown: its headers, then its body
  message.eml         the message as the server holds it, to open in a mail program
  attachments/        every attachment, inline images included; an attached message as an .eml
    figures.xlsx
Inbox/Projects/...    a mailbox inside another is a folder inside it
Archive/2025/03/...
```

- Each mailbox is a folder, nested as on the server. Under each, its messages are filed by year and month, local time,
  by when they arrived. Each message is a folder named `yyyy-MM-dd HHmmss - Sender - Subject`.
- A message in several mailboxes (Fastmail's labels) shows in each of them.
- Mailboxes with nothing in them are left out unless **Show empty folders** is on.
- Names are made as the Outlook source makes them:
  - a character Windows refuses becomes `_`;
  - a folder name is cut at 120 characters and a file name at 150, never mid-character;
  - two messages from the same sender with the same subject in the same second are told apart as `… (2)`, numbered in
    the order they arrived.
- `message.md` has the Outlook source's header block: From, To, Cc, Bcc for a draft, Date, Sent where it differs,
  Importance, Status, and the attachments as links into `attachments/`. A rule follows, then the body. HTML is
  converted to Markdown, and images sent inline link to their files in `attachments/`. A plain-text body is kept as it
  is. Whether a message has been read or flagged, and which mailboxes it is in, are left out of it, so the file never
  changes.

## Making a token

On **Fastmail**: Settings → Privacy & Security → **Manage API tokens** → **New API token**. Give it a name, choose the
type **JMAP**, and under Scopes tick **Email** and **Read-only access**. Copy the token: it is shown once. API tokens
need a Fastmail plan above Basic.

AnyFS only ever reads, but a read-only token keeps it so whatever happens. The **Test** button says when a token could
change mail.

On another server, make a bearer token for JMAP the way it offers, and give the server's session address or its host.

## Settings

| Setting | |
|---|---|
| Server | Fastmail's session address by default, `https://api.fastmail.com/jmap/session`. A host alone (`mail.example.com`) asks its `/.well-known/jmap`. |
| API token | The bearer token. Kept in AnyFS's secret store, never in the settings files. |
| Accounts | Empty shows your own mail account at the root. `*` shows every mail account the token reaches, mailboxes shared with you included, each as a folder at the root. So does a list of accounts by name, separated by commas; one account named alone is the root. |
| Show empty folders | Advanced. |
| Look for changes every (minutes) | Advanced, 5 by default. New mail shows up within this. 0 asks at the start only. |
| Requests at a time | Advanced, 4 by default, and never more than the server allows. |
| Trust any certificate | Advanced. For a test server with a self-signed certificate. |

## Build, test, install

Needs the .NET 10 SDK and the AnyFS source. `AnyFS.Sdk` is not on NuGet yet, so the plugin builds against an AnyFS
checkout, by default one beside this repository:

```
<any folder>/
  AnyFS/          git clone https://github.com/fiddyschmitt/AnyFS   (the version you run, e.g. git checkout v0.3.0)
  anyfs-jmap/     this repository
```

To use a checkout somewhere else, pass its path: `dotnet build -p:AnyFSRoot=/path/to/AnyFS/`. Where the checkout is
missing, the build stops with a message saying so. Build against the AnyFS version you run: the host refuses a plugin
built against a newer SDK than its own.

```bash
dotnet build anyfs-jmap.slnx -c Release
dotnet test anyfs-jmap.slnx

# against Fastmail (or another server with JMAP_LIVE_SESSION=https://…), read-only, structure only
JMAP_FASTMAIL_TOKEN=fmu1-… dotnet test tests/AnyFS.Sources.Jmap.Tests --filter FastmailLiveTests

# does the trimmed anyfs accept it? (a released anyfs binary, or `dotnet run --project src/AnyFS.App --` in the AnyFS checkout)
anyfs plugin check src/AnyFS.Sources.Jmap/bin/Release/net10.0/AnyFS.Sources.Jmap.dll
```

The unit tests run against `FakeJmap`, a JMAP server in memory. Every message, person and address in them is invented
(`example.test`), and a test fails if an address from any other domain appears in the tests or fixtures. Nothing from a
real mailbox belongs in this repository.

The live test checks the shape of your mailbox and never its content:
- the session and the accounts;
- year and month folders;
- the newest message's folder;
- that every file read is its listed length;
- how long a sync takes.

It writes only counts, numbers and yes/no to its output, never a path, a name or a subject, and deletes what the source
kept when it ends.

To install, copy `AnyFS.Sources.Jmap.dll` into the `plugins` folder beside AnyFS's `settings` folder and restart AnyFS.
**JMAP mail** then appears under Add source.

## How it works

- **Session:** read from the server address with the token. Redirects are followed by AnyFS rather than by .NET, so
  the token is sent only over https and only to the same site. The one exception is a host given alone, whose
  well-known address may send it on to another.
- **First read:** each account's mailboxes, and every message's few listing properties (sender, subject, date,
  mailboxes, size), in batches.
  - Each `Email/query` page is paired with an `Email/get` of its ids by back-reference.
  - Each request carries as many pairs as the server's `maxCallsInRequest` allows, each page as many messages as its
    `maxObjectsInGet` allows.
  - Bodies are not read at this stage.
  - Where a server allows 1,000 ids a get and 16 calls a request, 100,000 messages take about a dozen requests.
- **Kept between starts:** that index and the JMAP state strings, in the source's state folder. A restart serves the
  last tree at once and asks only what changed. Also kept: each message folder's listing (its Markdown's size, its
  attachments). A message never changes in JMAP, so its folder opens at once ever after.
- **Changes:** every *Look for changes every* minutes, one request per account asks `Mailbox/changes` and
  `Email/changes` since the states held. The same request fetches what was created or updated, by back-reference.
  - A message read or flagged changes nothing shown.
  - A label added or taken away moves the message's folder.
  - Where the server cannot say what changed (`cannotCalculateChanges`, after a long time off), the account is read
    whole again, and the old tree is served meanwhile.
- **Opening a message's folder** reads the message: its headers, its HTML body (up to 4 MiB), and its parts.
  Folders opened within 20 ms of each other share one request, as a file manager going through a month does.
- **Count files on start** reads every message not yet opened, fifty a request, so the count includes attachments.
  It also keeps every folder's listing for later.
- **Files:** `message.eml` and attachments are downloaded when opened.
  - A large file (1 MB or more) is read by ranged requests where the server takes them. AnyFS asks once and remembers.
  - Otherwise it is spooled to AnyFS's cache.
  - A download whose length is not the listed one fails rather than serving something else.
- **Limits:** requests at a time, calls a request and ids a get are all kept within the session's limits.
  - A 429 or 503 is waited out, as long as its `Retry-After` asks.
  - A limit the server says was passed is halved for the session, and the request is sent again.
- **Read-only:** only `Mailbox/get`, `Mailbox/changes`, `Email/query`, `Email/get`, `Email/changes` and downloads are
  ever sent, and a test holds the source to that.

## Staying movable into AnyFS

Written against `AnyFS.Sdk` alone, so it can become a built-in source later:

- Type id `jmap` and the setting names are what a built-in would use.
- Namespace and assembly are already `AnyFS.Sources.Jmap`.
- `MailNames.cs` and `AttachmentNames` are mirrored from the Outlook source (the AnyFS commit is named in the file).
  A test pins their output. A built-in would use the Outlook source's own, or a shared copy in the SDK
  (docs/spec.md 4.3).
- `MailHtml` is a small HTML-to-Markdown converter of its own, taken from the WordPress plugin's and tuned for mail.
  A built-in would use `AnyFS.Sources.Common.HtmlMarkdown`.
- `Bounded` stands in for `Parallel.ForEachAsync`, and `HttpClientHandler` for `SocketsHttpHandler`. The kept files are
  written with `Utf8JsonWriter` rather than the serializer: the trimmed host carries neither
  `System.Threading.Tasks.Parallel`, `System.Net.Security` nor `System.Text.Encodings.Web`.

## Known limits (first version)

- Mail only, read-only, bearer tokens only. No contacts or calendars yet (docs/spec.md 13). Fastmail offers its
  calendars over CalDAV only for now.
- No push: changes are asked for on the interval (one small request), not told as they happen.
- S/MIME is not opened: a signature or an encrypted message shows as its attachment.
- Folder names use this computer's time zone, as the Outlook source's do, so changing the time zone renames them.
- The body's Markdown differs in detail from the Outlook source's for the same HTML. The header block is the same.
- A message's body is read up to 4 MiB for its Markdown, which then says it was cut. `message.eml` is always whole.
