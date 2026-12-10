# AnyFS JMAP source: specification

Status: **approved 10-Dec-2026 and built** (phase 2). The decisions on the open questions are in section 14. Where the
build settled something the draft left open, the text says so.

A third-party AnyFS source plugin that shows JMAP mail (RFC 8620 core, RFC 8621 mail) as files, read-only. Fastmail
is the primary target. Only the standard is used, so Stalwart, Cyrus and other JMAP servers work too. The repository is
laid out like `anyfs-wordpress` and builds against an AnyFS checkout beside it (`../AnyFS`, SDK 0.3.0 today).

## 1. Repository and build

The layout is a copy of anyfs-wordpress, renamed:

```
anyfs-jmap/
  Directory.Build.props        as anyfs-wordpress's: net10.0, warnings as errors, AnyFSRoot defaulting to ../AnyFS/
  Directory.Build.targets      the "no AnyFS checkout" error
  global.json  .gitignore  LICENSE  README.md
  anyfs-jmap.slnx
  docs/spec.md                 this file
  src/AnyFS.Sources.Jmap/      the plugin (EnableDynamicLoading; AnyFS.Sdk referenced Private=false, ExcludeAssets=runtime)
  tests/AnyFS.Sources.Jmap.Tests/
    Fixtures/                  hand-written JMAP JSON (no real mail, ever)
```

- Type id `jmap`, type folder `jmap`, display name **JMAP mail**, namespace and assembly `AnyFS.Sources.Jmap`. These
  are the names a built-in source would use, so the plugin can move into AnyFS later, as the WordPress plugin can.
- Dependencies: only `AnyFS.Sdk` and the framework assemblies the trimmed host carries (plugin-authoring.md).
  `System.Text.Json` uses source generation, with no reflection. No MimeKit is needed: the `.eml` is the server's raw
  blob, and JMAP hands over decoded body text and per-part blobs. There's no `HttpClientHandler` →
  `SocketsHttpHandler`, for the reason anyfs-wordpress gives.
- `anyfs plugin check` must pass on the DLL. The README says so, as anyfs-wordpress's does.

## 2. Settings

| Setting | Kind | Default | Notes |
|---|---|---|---|
| **Server** (Primary) | text | `https://api.fastmail.com/jmap/session` | Either a session URL or a bare host. A bare host (`mail.example.com`) means `https://<host>/.well-known/jmap`. `https://` is assumed when no scheme is given. |
| **API token** | Secret, Required | | Sent as `Authorization: Bearer`. Kept in the host's secret store, never in `sources.json`. |
| **Accounts** | text | empty | Empty shows the primary mail account only. `*` shows every account the session has with the mail capability. Otherwise, a comma-separated list of account names or ids. See §4.1. |
| Show empty folders | bool, Advanced | off | Same meaning as Outlook's: mailboxes with nothing in them (and no subfolder with anything) are left out unless this is on. |
| Look for changes every (minutes) | int, Advanced | 5 | Outlook's label. 0 means at start only. Range 0–1440. |
| Requests at a time | int, Advanced | 4 | Capped by the session's `maxConcurrentRequests`. |
| Trust any certificate | bool, Advanced | off | For a lab with a self-signed certificate. Outlook and WordPress use the same wording. |

- `NormaliseSettings` stores the tidied server address: scheme added, whitespace trimmed, nothing else changed.
- `SuggestName` is the server's host with a leading `api.`/`jmap.` dropped (`fastmail.com`), via `SafeNames.Suggested`.
  When a single named account is set, its name is used instead.
- `Validate` rejects a non-http(s) server, an `http://` server other than `localhost` or a private address (a bearer
  token would go in clear), an empty token, and a minutes value out of range.
- **Test**: discovers the session, then lists the mail accounts it would show, each with its mailbox count and message
  count (`Email/query` with `calculateTotal`, `limit: 0`). It also gives the server's limits. When the token can write
  to an account it would show, Test still passes with a warning: "This token can change your mail. The source only
  reads, but a read-only token is safer: …". It checks this from `accountCapabilities["urn:ietf:params:jmap:mail"]`
  being present on an account whose `isReadOnly` is false.
- Phase 2 adds `Contacts` and `Calendars` booleans (default off), shown only when the session offers those
  capabilities (`ISettingVisibility` would need the session, so they are always shown and Test says when they are
  not offered).

**README instruction for Fastmail** (checked against Fastmail's help page "API tokens", 10-Dec-2026): Settings →
Privacy & Security → Manage API tokens → New API token. Choose type JMAP and the scopes **Email** and **Read-only
access**. The token is shown once. API tokens need a plan above Basic.

## 3. Session discovery (RFC 8620 §2)

1. A Server value with a path other than `/` is a session URL and is used as given. A bare host gives
   `https://<host>/.well-known/jmap`. DNS SRV (`_jmap._tcp`) is not looked up: the trimmed host has no DNS library,
   and a well-known URL is what Fastmail, Stalwart and Cyrus all answer.
2. `GET` the URL with the bearer token. **Redirects are followed by hand**, up to 5. .NET drops `Authorization` on a
   redirect, and `/.well-known/jmap` normally redirects. The token is re-sent only to `https` targets. A redirect to
   another *registrable* domain is followed only when the user's server value was a bare host. Otherwise the start
   fails with a message naming the target. See Q4.
3. The session object gives `capabilities` (core limits), `accounts`, `primaryAccounts`, `apiUrl`, `downloadUrl`
   (an RFC 6570 level-1 template with `{accountId}` `{blobId}` `{type}` `{name}`), `eventSourceUrl` and `state`.
   `apiUrl` and `downloadUrl` may be relative and are resolved against the session URL.
4. The source requires `urn:ietf:params:jmap:core` and `urn:ietf:params:jmap:mail`. A session without them fails
   permanently with "not a JMAP mail server".
5. Every API response carries `sessionState`. When it differs from the held session's `state`, the session is fetched
   again in the background: accounts may have appeared or gone, and limits may have changed. An account that has gone
   leaves the tree at that point (§7.4).

Core limits read from the session and used (§9): `maxConcurrentRequests`, `maxCallsInRequest`, `maxObjectsInGet`,
`maxSizeRequest`. Upload and set limits are irrelevant here.

## 4. Layout and naming

### 4.1 The tree

The layout matches the Outlook source's mail layout (MailTree.cs, MailNames.cs, ItemFiles.cs, "spec 7.7"):

```
Inbox/
  2026/
    10/
      2026-10-24 105729 - Adele Vance - Quarterly figures/
        message.md
        message.eml
        attachments/
          figures.xlsx
          image001.png
  Projects/                        a child mailbox: folders nest by Mailbox.parentId
    Acme/...
Archive/...
Sent/...
```

- **Root**: with one account shown (the default), the root holds that account's top-level mailboxes, exactly as an
  Outlook source's root holds its mailbox's folders. With two or more accounts shown, the root holds one folder per
  account, named by the account's `name` (e.g. `me@fastmail.com`, `shared@example.com`), and each of those holds that
  account's mailboxes. The shape depends on the **Accounts setting only**, not on what the server shares at a given
  moment. A share appearing or disappearing never moves every path. See Q2.
- **Mailboxes** are folders, nested by `parentId`, named by `MailNames.Folder(Mailbox.name)`. Siblings with the same
  name are numbered (`Projects (2)`), in `sortOrder`, then name, then id order, so the numbering is stable.
- **Under each mailbox**, its messages are filed in year/month folders (`2026/10`), local time, from `receivedAt`.
  This is `MailNames.Period`. A message with no date can't happen in JMAP (`receivedAt` is required), but the code
  keeps Outlook's `undated` fallback anyway.
- **A message's folder** is `yyyy-MM-dd HHmmss - Sender - Subject` (`MailNames.MessageFolder`). The time is
  `receivedAt` in local time, the date Outlook files by. The sender is `from[0].name`, else `from[0].email`, else
  `(no sender)`. The subject is `subject`, else `(no subject)`.
- **In a message's folder** go `message.md`, `message.eml` and, when the message has attachments, `attachments/`.
  `attachments/` holds every part JMAP lists in `Email.attachments`. That includes inline images. An attached message
  (`message/rfc822`) is a nested `.eml`. Names come from `AttachmentNames.For`: a nameless one becomes
  `attachment 1`, plus `.eml` for a message. Twins are numbered `report (2).pdf`.
- **A message in several mailboxes** (Fastmail's labels; any message whose `mailboxIds` has more than one key) shows
  in each of them, under the same folder name where nothing else collides. Its files are the same files, cached
  once by email id.
- Empty mailboxes are hidden unless *Show empty folders* is on. A mailbox that gains a message appears at the next
  sync.
- Room for phase 2 (§13): an account's root may later also hold `Address Books/` and calendar folders beside the
  mailboxes. A mailbox with a reserved name is then numbered, as Outlook numbers a mailbox folder called
  `Address Books`.

### 4.2 Names: collisions, long subjects, Windows-invalid characters

All of this is Outlook's `MailNames`, reproduced exactly so the names are byte-identical for the same input:

- **Invalid characters**: control characters and `\ / : * ? " < > |` become `_`. Whitespace runs (line breaks in a
  subject) become one space. Names never end in `.` or space. An empty name becomes `_`.
- **Length**: a folder name is cut at 120 characters and a file name at 150 with its extension kept. The cut uses
  `SafeNames.Cut`, so it never splits a surrogate pair or a combining sequence (Outlook's R16 fix). Short fixed file
  names (`message.md`) keep a path well inside Windows' limit even under deep mailboxes.
- **Collisions** inside one month folder are numbered `name (2)`, `(3)`, … (`DirNode.Unique`), compared
  case-insensitively, in order of (`receivedAt`, email id). Two messages in the same second from the same sender with
  the same subject are the realistic case. The order is deterministic, so a restart gives the same names. A new twin
  that sorts *before* an existing one (an import of old mail) can renumber the later one. That's accepted and
  documented, as it is for Outlook.
- Lookups are case-insensitive (`Capabilities.CaseInsensitive = true`).
- The date in a name is in this computer's time zone, as Outlook's is. Changing the time zone (or a DST rule) renames
  folders. That's documented, not fixed: it matches Outlook.

### 4.3 Mirror the Outlook helpers, or move them into AnyFS.Sdk?

`MailNames`, `AttachmentNames`, the `DirNode` tree and `MessageMarkdown` are `internal` to `AnyFS.Sources.Outlook`.

**Option A: mirror them in the plugin (recommended for v1).** Copy `MailNames` and `AttachmentNames` verbatim, with a
header naming the AnyFS commit they were taken from. Write a JMAP-shaped `MessageMarkdown` that produces Outlook's
header block line for line. Add a test that pins a table of names and a sample Markdown header taken from the Outlook
code's behaviour.
- For: no AnyFS change. It works with the released 0.3.0 host. It ships now.
- Against: drift. A future Outlook fix (another R16) has to be copied by hand. The pinning test makes the copy honest
  but can't notice an upstream change.

**Option B: move the shared parts into AnyFS.Sdk** (`MailNames`, `AttachmentNames`, and a dependency-free
`MailMarkdownHeader` builder over a small neutral model of from/to/cc/date/attachments).
- For: one source of truth. Outlook and JMAP (and any future IMAP source) can't diverge.
- Against:
  - It becomes public SDK surface, with the compatibility promise that brings.
  - The plugin would need an SDK newer than 0.3.0, and the host refuses a plugin built against a newer SDK than its
    own. So the plugin wouldn't load on the released AnyFS until the next release.
  - The **body** conversion can't move: Outlook's uses `AnyFS.Sources.Common.HtmlMarkdown` (ReverseMarkdown and
    HtmlAgilityPack), which the SDK can't take on as dependencies. So only names and the header block would be shared.
  - Outlook's `MailItem` model would need an adapter.

**Recommendation:** A now, and B as a separate AnyFS change once you want it. The plugin is then switched over in one
commit, with the pinning test kept as the check that nothing moved. No AnyFS change is made without your say-so.

## 5. message.md

The shape is Outlook's `MessageMarkdown` for a message. UTF-8, no BOM, `\n` line ends.

```
# Quarterly figures

**From:** Adele Vance <adele@example.test>  
**To:** Bob <bob@example.test>; carol@example.test  
**Cc:** …  
**Date:** Fri 24 Oct 2026 10:57 (UTC+11:00)  
**Sent:** …                         only when sentAt and receivedAt differ by more than a minute
**Importance:** high                only when high or low (Importance / X-Priority headers)
**Status:** draft, never sent       for a $draft message (and Bcc is shown then)
**Attachments:** [figures.xlsx](attachments/figures.xlsx) (48.2 KB), [fwd.eml](attachments/fwd.eml) (a message)

---

<body>
```

- Addresses are `Name <address>`, or whichever part exists (Outlook's `MailAddress.ToString`), joined with `; `. A
  group address (RFC 8621 `GroupedAddresses`) is shown flattened.
- **Date** is `receivedAt` in local time, in Outlook's format `ddd d MMM yyyy HH:mm (UTCzzz)`.
- **Body**: the HTML body (`htmlBody` parts' `bodyValues`, concatenated) converted to Markdown. `cid:` references are
  rewritten to `attachments/<name>`, matched by the part's `cid`. Without HTML, the `textBody` values are used as they
  are. A body the server truncated (`isTruncated`, past `maxBodyValueBytes` of 4 MiB) ends with a line saying so and
  pointing to `message.eml`. A part whose charset the server couldn't decode (`isEncodingProblem`) gets a line saying
  so.
- **HTML → Markdown**: the plugin can't use `HtmlMarkdown`/ReverseMarkdown (HtmlAgilityPack isn't in the trimmed host;
  that's why anyfs-wordpress has `WpHtml`). The plugin starts from `WpHtml` and adapts it for mail: layout tables
  flattened, `<style>`/`<head>`/comments and tracking pixels dropped, `<blockquote>` replies kept as quotes, runs of
  blank lines collapsed as Outlook does. Its output won't be byte-identical to Outlook's body for the same HTML. The
  header block will be. See Q3.
- **Left out on purpose**: keywords (seen, flagged), mailboxes/labels and thread. A message's content is immutable in
  JMAP, so leaving out the mutable state makes **`message.md` immutable too**. Its size never changes, and its listing
  can be kept forever (§7). Outlook doesn't show these either.
- S/MIME: not opened in v1. `smime.p7s` and encrypted `smime.p7m` show as attachments. Outlook's `Security:` line is
  omitted.

## 6. Blobs: message.eml, attachments, range reads

- `message.eml` is `Email.blobId` downloaded through `downloadUrl`. Its length is `Email.size`, which RFC 8621 defines
  as the raw message's size in octets, so it's known from the index without opening anything.
- An attachment is the part's `blobId`. Its length is `EmailBodyPart.size`, defined as the octet count after
  transfer decoding, and the download is decoded content.
- `type` in the template is the part's type (`application/octet-stream` for the `.eml`). `name` is the file name,
  percent-encoded.
- **Range reads**: RFC 8620 doesn't promise `Range` on downloads. The first download for a source sends
  `Range: bytes=0-`.
  - A `206` with `Content-Range` means the server takes ranges. Files then open through `RandomAccessOverStream`,
    each re-open being a ranged GET.
  - A `200` means it doesn't. Files then open through `SpoolCache` in `Context.CacheDirectory`: one download shared by
    readers, sub-ranges served as they arrive.
  - The verdict is held per source. A small file (under 1 MiB) always spools.
- Blobs are immutable, so a spooled copy is keyed by `accountId/blobId` and never goes stale.
- A download whose length isn't the listed one (a server whose `size` is an estimate) fails the read with
  `Unavailable` and logs the two numbers. If live tests show a server that does this, the fallback is Outlook's
  `SettleAsync`: read the part whole when the folder is opened. See Q8.

## 7. Index, incremental sync and caching

### 7.1 What is kept

As Outlook keeps its mailbox (`MailboxIndex`, `ItemListings`), so a restart serves the last tree at once:

- **The mail index** (`mail-index.json.gz` in `Context.StateDirectory`). Per account: the `Mailbox` state string and
  each mailbox (id, name, parentId, role, sortOrder); the `Email` state string and each email's **light properties**
  (`id, blobId, mailboxIds, receivedAt, sentAt, size, from[0], subject, hasAttachment`, and whether `$draft` is set).
  It holds ids, names, subjects and dates only, never a body (as Outlook's index says of itself). The file also
  carries a format version, the session URL, the account id, and the settings that shape the tree. A file made for
  anything else is not read.
- **Item listings** (`item-listings.json.gz`): for each email id, its files' names and lengths (`message.md`,
  attachments). An email's content is immutable, so an entry is valid until the email is destroyed. This is what
  lets a message folder list with exact sizes after a restart without fetching its body.
- The **tree** is built from the index (an immutable `MailTree`-like structure, swapped in whole after each sync, as
  Outlook does). Listing a mailbox, year or month asks nothing of the server.

For scale: Fastmail's 100,000-message accounts are realistic. The light properties are about 200 bytes an email, so
about 20 MB in memory and about 4 MB gzipped on disk.

### 7.2 The first read of an account

One batched request pipeline:

1. `Email/get` with `ids: []` to take the Email **state before** the query, and `Mailbox/get` (all), in one request.
2. `Email/query` (no filter, sort `receivedAt` desc, `collapseThreads: false`, `calculateTotal: true`) paged by
   `position`. Each page is paired with an `Email/get` of the light properties by back-reference (`#ids` →
   `/ids`). As many page pairs go in one request as `maxCallsInRequest / 2` allows, each page sized to
   `min(maxObjectsInGet, 1000)`. The server may cap `limit`, so the next position comes from the ids actually
   returned.
3. Then `Email/changes` from the state taken in step 1. This catches whatever moved while the pages were read
   (position paging can skip or repeat under concurrent change, and this repairs it).
4. The tree is built and swapped in. Progress is reported ("Reading account me@fastmail.com: 40,000 of 102,311
   messages") and the count is set.

The source's start (`OnInitialiseAsync`) waits only for the session, plus the kept index if there is one. Without a
kept index, the first listing of the root waits for the first read, as WordPress's sections do.

### 7.3 A sync (every *Look for changes every* minutes, and at start after a kept index is loaded)

One request per account: `Mailbox/changes` and `Email/changes` from the held states (`maxChanges` 1000), each followed
by a back-referenced `Mailbox/get` / `Email/get` of `#created` and `#updated`.

- Mailbox changes whose `updatedProperties` are only counts (`totalEmails`, `unreadEmails`, …) are ignored.
- Email `updated` entries are fetched for their light properties, because `mailboxIds` (a label added or removed) and
  `$draft` are what can change. Keywords like `$seen` cause an update that changes nothing visible, and nothing is
  rebuilt for those.
- `destroyed` ids leave the index and their item listings and spooled blobs are dropped.
- `hasMoreChanges` repeats from `newState` until it's false.
- When nothing changed (the normal case), the whole sync is one small request per account.
- When something changed, the tree is rebuilt from the index (in memory, milliseconds) and swapped. The index file
  is saved at most every 30 s and when the source stops.

**`cannotCalculateChanges`** (the server no longer has history back to the held state, e.g. after a long time off):
the account is read again as in §7.2. The old tree is served meanwhile, item listings of ids that still exist are
kept, and the source isn't marked Degraded for it, since it's normal. The same happens when a kept index's account is
gone or the server's `Mailbox` state can't be resolved.

### 7.4 Fit with AnyFS's caching

- **Not `KeptListings`.** JMAP gives the whole account's index for a few requests, and change sets are per email
  rather than per folder. One email's labels change two month folders in two mailboxes. Outlook's approach (index +
  item listings, tree swapped whole) fits that directly. Mapping it onto `KeptListings`' `StampOf` + `ChangesOf`
  would need a stamp on the root alone and a translation of every email change into whole-folder listings, for no
  gain. See Q1. What is shared with the SDK: `SpoolCache`, `RandomAccessOverStream`, `SourceCounters`,
  `UpstreamRequestsHandler`, `UpstreamPatience`, `SafeNames`.
- **Message folders** are listed when opened: one `Email/get` of the full properties (§5), then the Markdown is
  built, its length kept as an item listing and the bytes kept in a small memory cache (latest 200 messages). Opens
  that arrive within 20 ms of each other are coalesced into one `Email/get` of up to 50 ids, since a file manager
  opening a month folder asks for many at once.
- **Count files on start** (`ICountable`): the mailbox, year and month levels are counted from the index at once.
  Then every message without an item listing is read in batches (50 full emails per `Email/get`, several gets per
  request), building and keeping its item listing. Until that's done the count says `InProgress`, and `Complete`
  after. Without the option, message folders count as 2 files each (+1 folder with attachments), as Outlook's
  `CountOf`, with `Unknown`.
- **Health**: `HealthFollowsCalls = false`. A sync or read that fails marks the source Degraded with what failed. The
  next one that succeeds marks it Ready.
- **An account that has gone** from the session: its folder (multi-account) or the root's contents (single account)
  is empty. The tile holds Degraded with "account X is no longer shared with you", and its index section is dropped.

### 7.5 Push (EventSource): not in v1

Polling costs one tiny request per account every few minutes, and it's almost always "no change". Push (an
`eventSourceUrl` with `types=Email,Mailbox`, `closeafter=no`, `ping=60`) would bring new mail in seconds instead of
minutes. It would also cost a long-lived connection per source, reconnect and backoff logic, and care with the host's
stalled-upstream accounting (an open stream that sends only pings). For a filesystem view of mail, minutes is fine.

**Recommendation: leave it out of v1.** It's not designed out: the sync is one entry point (`SyncAsync(reason)`),
so a later push listener calls it on a `StateChange` and becomes *Look for changes every = 0 → push where offered*.

## 8. Reading: the method calls used

All read-only: `Mailbox/get`, `Mailbox/changes`, `Email/query`, `Email/get`, `Email/changes`, and downloads. No
`/set`, `/import`, `/copy` or upload is ever sent. A unit test asserts that the fake server sees no other method
name.

`Email/get` for a message folder: `properties` = `id, blobId, messageId, from, sender, to, cc, bcc, replyTo, subject,
sentAt, receivedAt, size, keywords, header:Importance:asText, header:X-Priority:asText, textBody, htmlBody,
attachments, bodyValues`; with `fetchHTMLBodyValues: true` (and `fetchTextBodyValues` true only where there's no
HTML, decided per message in a second call if needed) and `maxBodyValueBytes: 4194304`.

`using` is always `["urn:ietf:params:jmap:core", "urn:ietf:params:jmap:mail"]`.

## 9. Limits and rate limiting

- **Concurrency**: at most `min(Requests at a time, maxConcurrentRequests)` API requests in flight. Downloads have a
  separate gate of the same size, since servers count them apart.
- **Calls per request**: never more than `maxCallsInRequest`. Batches are built to that number.
- **Objects per get**: never more than `maxObjectsInGet` ids in one `/get`, whether listed literally or back-referenced.
  A back-referenced query page is sized so its `/get` stays within it.
- **Request size**: requests are small (ids only), but a request is split if its JSON would exceed `maxSizeRequest`.
- **Fastmail**: its values come from its session like anyone's. None are hard-coded. The live Fastmail test logs the
  values it was given (numbers only), so the README can mention them.
- **HTTP 429 / 503** with `Retry-After`: wait that long, calling `UpstreamPatience.ThrowIfOutlasted(wait)` first, so a
  person's call isn't held past their patience. Without `Retry-After`: back off 1, 2, 4 … 60 s, five tries for a walk
  or sync, one retry for a person's call.
- **Request-level `urn:ietf:params:jmap:error:limit`** (problem details with `limit`): the named limit is lowered for
  the session, and the request is split and retried.
- **Method-level `requestTooLarge`**: the batch is halved and retried, down to one id.

## 10. Error handling

| Where | What | Result |
|---|---|---|
| Start | network failure, 5xx | `SourceFailedException(permanent: false)`: the host retries with backoff |
| Start | 401 | permanent: "The server refused the token. Make a new one (README: read-only mail token)." |
| Start | 403, or no mail capability, or not JSON | permanent: "not a JMAP mail server" / "the token has no mail access" |
| Start | Accounts setting names no account in the session | permanent, listing the accounts there are |
| Sync | 401 | Held Degraded "token refused"; the tree is still served from the index; retried each interval |
| Sync | network, 5xx, `serverUnavailable`, `serverFail` | Degraded; old tree kept; retried at 30 s then the interval (as WordPress's `Refreshing`) |
| Sync | `cannotCalculateChanges` | full re-read of that account (§7.3), not Degraded |
| Sync | `accountNotFound` / account gone from session | §7.4 |
| Request | `unknownCapability`, `notJSON`, `notRequest`, `unknownMethod`, `invalidArguments`, `invalidResultReference` | a bug or an incompatible server: logged with the method and arguments (no mail content), Degraded |
| Request | `limit`, `requestTooLarge` | §9 |
| Request | `serverPartialFail` | the call is retried once, then treated as failed |
| Message folder | email `notFound` (destroyed since the last sync) | `VfsError.NotFound`, and a sync is started |
| Download | 404 | `NotFound`, and a sync is started |
| Download | 401/403 | `AccessDenied` |
| Download | length mismatch | `Unavailable`, logged (§6) |
| Any | a quiet answer | `UpstreamRequestsHandler`'s two-minute body stall → `IOException`, treated as a network failure |

Logs never contain subjects, names, addresses or bodies above debug level. Ids, counts and method names only.

## 11. Tests

### 11.1 Unit tests (no network, no real mail)

`FakeJmap`, an `HttpMessageHandler` in the style of `FakeWordPress`, holds an in-memory model of accounts, mailboxes
and emails built in C#. Every person, domain and message in it is invented (`*.example.test`). It answers:
- the well-known redirect and the session;
- API requests: it parses the method calls, resolves back-references, and answers `Mailbox/get|changes`,
  `Email/query|get|changes` with real state strings and a change log it can truncate (to provoke
  `cannotCalculateChanges`);
- downloads, with and without `Range`;
- injected faults: 401, 429 with `Retry-After`, `limit` problems, `requestTooLarge`, a session state change;
- limits smaller than Fastmail's, so batching is exercised with small data.

`Fixtures/` holds hand-written JSON in the shapes Fastmail, Stalwart and Cyrus use (session objects with their real
capability keys and limits, an `Email/get` response with nested body parts), plus synthesised `.eml` files. Responses
may also be recorded from the Stalwart lab, which holds only synthesised mail. Nothing is ever taken from a real
mailbox. A test fails the build if a fixture contains an address outside `example.test`/`example.com`/`example.org`.

Cases:
- `SourceContractTests` on a `message.md`, and on an attachment read through the spool and through ranges;
- the layout: nesting, year/month, a message in three mailboxes shown in each, empty mailboxes hidden and shown;
- names: twins numbered in a stable order, a 300-character subject, an emoji and a combining accent at the cut,
  every invalid character, a subject of only invalid characters, no subject, no sender, line breaks in a subject;
- a table pinning `MailNames` output against values from the Outlook code (§4.3);
- the Markdown: header lines (Sent shown only past a minute, draft Bcc, importance), cid rewriting, HTML and
  text-only bodies, a truncated body, an attached message;
- sync: created, destroyed, a label added and removed (a folder appears and goes), keyword-only updates rebuilding
  nothing, `hasMoreChanges` paging, `cannotCalculateChanges` re-walk, restart from the kept index asking only for
  changes;
- limits: never more than `maxCallsInRequest` / `maxObjectsInGet` / concurrent requests (the fake counts);
  429 honoured; `limit` and `requestTooLarge` splitting;
- multi-account: one account at the root, two as folders, an account disappearing;
- read-only: no method other than the read set is ever sent;
- session discovery: a manual redirect keeping the token on https, refusing a cross-domain redirect from a session URL.

### 11.2 The Stalwart lab: dropped

Decided 10-Dec-2026: no local lab. The live check is against Fastmail (11.3), which can also point at any other
server's session (`JMAP_LIVE_SESSION`). The fake server in 11.1 carries the cases a seeded lab would have.

### 11.3 Fastmail, optional (`JMAP_FASTMAIL_TOKEN`)

`Inconclusive` without the variable. It checks **structure only**:
- the session is discovered from the default URL;
- the primary account has a mail capability;
- `Mailbox/get` parses, and an Inbox role exists;
- a listing of the root and of one month folder succeeds;
- one message folder opens, and the lengths of `message.md` and `message.eml` equal their reads;
- the range verdict;
- the limits.

It writes only counts, numbers and true/false to the test output. Never a path (paths contain subjects), a name or
content. It never exports. It's read-only by construction (§8), and a read-only token is what the README tells you to
use.

## 12. Known limits (v1)

- Read-only. Mail only. No S/MIME opening. No push.
- Names use local time (as Outlook's do), so changing the time zone renames folders.
- The HTML-to-Markdown body differs in detail from Outlook's (§5, Q3).
- No threads view, no search folders, no keyword (flag/seen) display.

## 13. Phase 2, not designed out

- **Contacts** (RFC 9610, `urn:ietf:params:jmap:contacts`: `AddressBook`, `ContactCard` as JSContact): an account's
  `Address Books/<book>/<Name>.vcf`, with names via `MailNames.ContactFile`, as Outlook names contacts. It needs a
  JSContact → vCard 4 writer (RFC 9555 maps the two). The sync engine is already per data type and per account (a
  state string each), and the index file is versioned with per-type sections. So it's one more type: `AddressBook`
  and `ContactCard` `/get` and `/changes`.
- **Calendars** (`urn:ietf:params:jmap:calendars`, still a draft): a calendar's events in year/month folders, a folder
  per event `yyyy-MM-dd HHmm - Subject` with `event.md` and `event.ics`, as Outlook's. It needs a JSCalendar → iCalendar
  writer and a recurrence window (Outlook's "months back/ahead" settings).
- Fastmail offers calendars over CalDAV only for now (its developer page, 10-Dec-2026), and its contacts over JMAP
  (the "Contacts and contact groups" token scope). Fastmail serves CardDAV and CalDAV too. If its JMAP contacts or calendars turn out to be incomplete, phase 2 may
  read those instead (Q10).
- Both get an account-root folder beside the mailboxes. A mailbox of the same name is numbered (§4.1).

## 14. Decisions (10-Dec-2026)

1. **Caching model:** Outlook's (a kept index and kept item listings, tree swapped whole), not `KeptListings`.
2. **Accounts:** one account (the primary by default) puts its mailboxes at the root. Several (`*` or a list) put a
   folder per account at the root. The setting decides this, not the server.
3. **Body Markdown:** a mail-tuned copy of `WpHtml` (`MailHtml`). The header block is Outlook's exactly.
4. **Sign-in:** bearer token only, to start.
5. **Spec 7.7:** not available. The layout is taken from the Outlook code.
6. **Fastmail wording:** checked (section 2).
7. **Lab:** none. Live tests against Fastmail (section 11).
8. Defaults taken where no answer was given:
   - redirects as in section 3 (token over https to the same site only, other sites only from a bare host);
   - mirror the Outlook helpers now (section 4.3);
   - trust part sizes and fail a mismatched read (section 6);
   - this file stays in the repository.

**Settled in the build:**
- The kept files are written with `Utf8JsonWriter` and read with `JsonDocument` by hand. The serializer's generated
  code reaches `System.Text.Encodings.Web`, which the trimmed host lacks, and `anyfs plugin check` failed on it.
- Each kept attachment listing holds its blob id and type, so an attachment opens after a restart without its
  message being read again.
- The body is read through `htmlBody` alone (`fetchHTMLBodyValues`). RFC 8621 puts a message's plain text there when
  it has no HTML, so the second call that section 8 allowed for is never needed.
