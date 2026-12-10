# AnyFS JMAP source (plugin)

A third-party [AnyFS](https://github.com/fiddyschmitt/AnyFS) source plugin that shows the mail on any JMAP server
(RFC 8620, RFC 8621) as files, read-only, signed in with an API token.

The layout is the Outlook source's:

```
Inbox/2026/10/2026-10-24 105729 - Adele Vance - Quarterly figures/
  message.md          the message as Markdown: its headers, then its body
  message.eml         the message as the server holds it
  attachments/        every attachment, inline images included
    figures.xlsx
Inbox/Projects/...    a mailbox inside another is a folder inside it
```

- Each mailbox is a folder, nested as on the server. Its messages are filed by year and month of arrival (local time).
- A message in several mailboxes shows in each of them.
- Empty mailboxes are left out unless **Show empty folders** is on.
- Names are made as the Outlook source makes them: characters Windows refuses become `_`, long names are cut, and
  duplicates are numbered `(2)`.

## Setup

1. **Make a read-only token on your server.** It must be a bearer token for JMAP with mail access only.
   On Fastmail: Settings → Privacy & Security → Manage API tokens → New API token, type **JMAP**, scopes **Email**
   and **Read-only access**. Copy it: it is shown once.
2. **Install the plugin.** Copy `AnyFS.Sources.Jmap.dll` into the `plugins` folder beside AnyFS's `settings` folder,
   and restart AnyFS. Get the DLL from a [release](../../releases) or from the `build` workflow's artifact.
3. **Add the source.** Choose **JMAP mail** under Add source, fill in the settings below, and press **Test**. It warns
   if the token could change mail.

| Setting | |
|---|---|
| Server | The server's session address, or just its host (`mail.example.com`, which asks its `/.well-known/jmap`). Defaults to Fastmail's. |
| API token | The bearer token. Kept in AnyFS's secret store, never in the settings files. |
| Accounts | Empty: your own mail. `*`: every account the token reaches, each as a folder. Or a comma-separated list of account names. |
| Show empty folders | Advanced. |
| Look for changes every (minutes) | Advanced, 5 by default. `0` checks only at start. |
| Requests at a time | Advanced, 4 by default, never more than the server allows. |
| Trust any certificate | Advanced. For a test server with a self-signed certificate only. |

## Build and test

Needs the .NET 10 SDK and an AnyFS checkout beside this repository (`AnyFS.Sdk` is not on NuGet yet):

```
<any folder>/
  AnyFS/          git clone https://github.com/fiddyschmitt/AnyFS   (the version you run, e.g. git checkout v0.3.0)
  anyfs-jmap/     this repository
```

Build against the AnyFS version you run: the host refuses a plugin built against a newer SDK. For a checkout elsewhere,
pass `-p:AnyFSRoot=/path/to/AnyFS/`.

```bash
dotnet build anyfs-jmap.slnx -c Release
dotnet test anyfs-jmap.slnx

# does AnyFS accept the DLL? (from the AnyFS checkout)
dotnet run --project src/AnyFS.App -- plugin check ../anyfs-jmap/src/AnyFS.Sources.Jmap/bin/Release/net10.0/AnyFS.Sources.Jmap.dll
```

The unit tests run against an in-memory JMAP server with invented data (`example.test`). Nothing from a real mailbox
belongs in this repository.

An optional live test checks the *shape* of a real mailbox (accounts, folders, that file lengths match) and writes only
counts and yes/no, never a name or subject:

```bash
read -rs JMAP_FASTMAIL_TOKEN && export JMAP_FASTMAIL_TOKEN   # JMAP_LIVE_SESSION=https://… for another server
dotnet test tests/AnyFS.Sources.Jmap.Tests --filter FastmailLiveTests
unset JMAP_FASTMAIL_TOKEN
```

## CI and secret scanning

- `.github/workflows/build.yml` builds the DLL against a pinned AnyFS release, runs the tests and `plugin check`, and
  uploads the DLL as an artifact. Pushing a tag like `v0.1.0` also publishes a release with the DLL and its checksum.
- `.github/workflows/secrets.yml` scans the full history with gitleaks on every push and pull request, and weekly.
- Locally, `pre-commit install` enables the same gitleaks check before each commit (`.pre-commit-config.yaml`).

## How it works

- **First read:** each account's mailboxes and every message's listing properties (sender, subject, date, mailboxes,
  size), in batches within the server's limits. Bodies are not read yet.
- **Kept between starts:** that index and the server's state strings, so a restart serves the last tree at once and
  asks only what changed.
- **Changes:** every *Look for changes* interval, one request per account asks what changed. Where the server cannot
  say, the account is read again whole, and the old tree is served meanwhile.
- **Opening a message** reads its headers, body (up to 4 MiB) and parts. `message.eml` and attachments are downloaded
  when opened, by ranged requests where the server allows.
- **Token safety:** redirects are followed by the plugin so the token goes only over https and only to the same site
  (a host given alone may be sent on to another).
- **Read-only:** only `Mailbox/get`, `Mailbox/changes`, `Email/query`, `Email/get`, `Email/changes` and downloads are
  ever sent, and a test holds the source to that.

The design is in [docs/spec.md](docs/spec.md). The code uses only `AnyFS.Sdk`, with the type id `jmap`, so it can become
a built-in source later.

## Known limits

- Mail only, read-only, bearer tokens only. No contacts or calendars.
- No push: changes are polled.
- S/MIME is not opened: a signed or encrypted message shows as its attachment.
- Folder names use this computer's time zone, so changing it renames them.
- A body's Markdown is cut at 4 MiB (it says so). `message.eml` is always whole.
