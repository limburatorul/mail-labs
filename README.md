# Mail Labs

A mail client for Windows and Linux, with an app for Android (the same "macOS 27" look as Event Labs and Cron Labs): mail, contacts and calendar, built so the window never waits for a server. Windows uses WPF; Linux uses Avalonia with WebKitGTK; both share one core (`src/MailLabs.Core`).

## What it does

**Mail**
- IMAP (with IDLE: new mail shows up within seconds), POP3, SMTP. Several accounts, a unified inbox, Unread and Starred views.
- Everything is cached locally in SQLite: the list opens instantly and scrolls smoothly with 100,000+ messages, and mail you have read stays readable offline. Every message is downloaded in the background after the folders are read (inbox first, then sent, the other folders, Spam and Trash last; new mail as soon as it arrives), so the whole mailbox reads and searches offline; a message you open before its turn is fetched at once on a connection of its own, and the next few in the list with it.
- Actions (read, star, move, delete, spam, tags) apply to the list at once and go to the server in the background; if the server refuses, they are undone.
- Mark as read / unread from the reader's envelope button, the list's menu or M; opening a message marks it read at once, after 3 seconds, or never (Settings › General), like Outlook's reading pane.
- Full-text search across every folder, accents ignored (`sedinta` finds "Ședință"), with `from:` `to:` `subject:` `body:` `tag:`. Quick filters: unread, starred, with attachments.
- Reader: HTML mail with scripts off and remote images blocked until you allow them (per message, or always for a sender). Links show where they go and open in the browser; links in Spam don't open. Conversation strip, attachments (open/save, marked as downloaded from the internet), calendar invitations ("Add to calendar"), view source, print, save as .eml.
- Compose: rich text (bold, lists, quote, links, pictures), reply/reply all/forward with the original quoted, attachments by button or drag & drop, address completion from contacts and from people you write to, drafts.
- Tags in the sidebar: a click lists every message with a tag, from all accounts; `tag:work` finds them in search.
- Folders: drag messages onto them, Move to / Tag menus, Archive, Empty Trash/Spam, mark all read.
- Thunderbird-style keyboard: Ctrl+N, Ctrl+R, Ctrl+Shift+R, Ctrl+L, Del, M, S, J / Shift+J, A, Enter, Ctrl+K, F5.
- Notification-area icon with new-mail notifications; can be the default mail app (mailto: links).

**Sending and following up**
- Undo send: a message waits 10 seconds (5 to 30, or off) with an Undo capsule; Undo opens it again as it was.
- Send later from the arrow next to Send (in an hour, tomorrow morning, Monday morning, any time). Scheduled mail is listed under Scheduled, where it can be opened, changed or cancelled. It goes out while Mail Labs runs (it stays in the notification area); anything due while it was closed goes at the next start.
- Remind me if nobody replies (1 day, 3 days, a week): a notification when no answer came, and an Awaiting reply list.
- Templates: whole messages (subject, recipients, text, attachments) with placeholders such as {first name} and {date}; Quick text for short snippets.
- Signatures as in Outlook: a library of named signatures written as they will look (formatting, links, a logo that travels inside the message), and for each address one for new messages and one for replies and forwards. In a message the Signature button swaps it in place; changing From brings that address's own. Outlook's signatures import on Windows, Thunderbird's with its accounts.
- Identities: several From addresses per account, each with its own name, signatures and Reply-To; replies pick the address the mail was sent to.
- A check before sending: a recipient you've never written to whose domain looks like one you know (gmial.com) is pointed out.

**Inbox tools**
- Snooze (Later today, Tomorrow, This weekend, Next week, any time): the message leaves the list and comes back unread at that time.
- Remind me (Later today, This evening, Tomorrow morning, Next week, any time): the message stays where it is; at that time a notification, the message marked unread and on top of the Reminders view. A reminder follows its message to another folder, and one missed while Mail Labs was closed comes at the next start.
- Pin to top (P). Quick actions on hover: archive, snooze, read/unread, pin, delete.
- One-click unsubscribe (RFC 8058) when the sender allows it, otherwise by mail or on their page.
- Tracking pixels stay blocked even when a sender's images are allowed, and the message says so.
- Optional inbox categories: People, Newsletters, Notifications (Settings > General).
- Conversations grouped per folder, with a compact conversation bar.
- Sort the list by date, sender, subject (Re:/Fwd: ignored), size, unread, starred or attachments, either way round; each folder remembers its order, and pinned messages stay on top.
- Screener (optional): mail from someone new waits in Screener until you allow or block the sender.
- Senders: every sender with how much mail they sent, sortable; archive, delete, mark read, unsubscribe or block all of it in one go.
- Block a sender or a whole domain: their mail goes straight to Trash (or Spam).
- Attachments: every file you received in one list, by type, sender and name.
- Saved searches appear as folders, with their unread count.
- Contact card: first contact, how much you wrote to each other, recent conversations and shared files.
- Notes on messages, mute a conversation, Quick Steps (several actions in one click, Ctrl+Shift+1 to 9), colour rules for the list.

**Safety**
- Warnings in the message, worked out on your PC: a name that doesn't match the address, look-alike domains, Reply-To elsewhere, failed SPF/DKIM/DMARC, links whose text names another site, dangerous attachments. Links are turned off in messages that look like phishing until you choose otherwise.

**Encryption (OpenPGP)**
- Make, import, export and back up keys (ed25519/cv25519); keys from Thunderbird or GnuPG import as they are.
- Sign and encrypt from compose; encrypted and signed mail is opened and checked in the reader. Encrypted mail stays encrypted in the cache and in Sent.
- Autocrypt: keys travel in the headers of ordinary mail, so encrypting to other Autocrypt users (Thunderbird and others) needs no key exchange.

**Tasks**: a task list with due dates and reminders; a task can be made from a message.

**Filters and spam**
- Filters like Thunderbird's: conditions (from, to, cc, subject, body, anywhere, attachments, size; contains, is, begins/ends with, regex…), all/any, actions (move, copy, mark read, star, tag, spam, delete, stop). They run on new mail, or on a folder on demand.
- Adaptive spam filter (Bayesian, Robinson–Fisher, like Thunderbird's): learns from Spam / Not spam. Not spam also remembers the sender: what your mail server puts in Spam from them comes back to the inbox (and through your filters), when its DKIM signature shows it is really theirs. Spam forgets them again.

**Import**
- Thunderbird: accounts (IMAP, POP, Local Folders) with their identities and signatures, local mail (mbox, with read/replied/starred marks), filters (`msgFilterRules.dat`), address books, local calendar, spam training (`training.dat`).
- Outlook (classic): POP/IMAP accounts from the registry, with their passwords when Windows can decrypt them; its signatures, pictures included (Settings, Accounts, Signatures, Import from Outlook).
- eM Client: best effort (see below).
- Any app: `.mbox` and `.eml` files; `.vcf` contacts; `.ics` calendars (also by drag & drop).

**Contacts and calendar**: an address book (vCard import/export) and a month calendar with events, repeating events, reminders 15 minutes before, and .ics import/export. CalDAV and CardDAV sync both ways with iCloud, Fastmail, Nextcloud and other standard servers.

**Themes**: Follow Windows, Light, Dark, Midnight, Graphite, Forest, Ocean, Rose, Lavender, Sand (Settings › Appearance), switched live.

**Languages**: English, Deutsch, Español, Français, Italiano, 日本語, Polski, Русский, Türkçe, 简体中文, 繁體中文. Mail Labs follows the system's language; Settings › General picks another. The translations were made by Claude and haven't been checked by native speakers yet: corrections are welcome (`src/MailLabs.Core/Lang/<code>.json`, keyed by the English text; `dotnet run --project tests/MailLabs.Check` checks them).

## Install and updates

Download `MailLabs-v<version>-setup.exe` from [Releases](https://github.com/limburatorul/mail-labs/releases). It installs for the current Windows user (no administrator rights), adds Mail Labs to Windows' Default apps for mailto: links, and uninstalls cleanly; your mail and settings stay in `%APPDATA%`.

Mail Labs checks this repository's latest release at start and every hour. An update shows in the sidebar; Install downloads it, checks its size and SHA-256 against the release's `latest.json`, and restarts into the new version.

Data lives in `%APPDATA%\ProtagonistLabs\Mail Labs` (`mail.db`, `settings.json`; passwords encrypted with Windows for your user). `MAILLABS_DATA=<folder>` runs it on another folder, for testing.

### Linux

Each release has a package for the three families, all x86_64, built and tried on Linux Mint 22, Fedora 45 and CachyOS:

| Distribution | File | Install |
|---|---|---|
| Debian, Ubuntu, Mint | `mail-labs_<version>_amd64.deb` | `sudo apt install ./mail-labs_<version>_amd64.deb` |
| Fedora, RHEL | `mail-labs-<version>-1.fc45.x86_64.rpm` | `sudo dnf install ./mail-labs-<version>-1.fc45.x86_64.rpm` |
| Arch, CachyOS, Manjaro | `mail-labs-bin-<version>-1-x86_64.pkg.tar.zst` | `sudo pacman -U mail-labs-bin-<version>-1-x86_64.pkg.tar.zst` |
| anything else | `mail-labs-<version>-linux-x64.tar.gz` | unpack anywhere and run `mail-labs/mail-labs` |

The app goes to `/opt/mail-labs` with `mail-labs` on the path and a menu entry. It needs WebKitGTK 4.1, GTK 3 and libsecret (the packages pull them in). Passwords go to the desktop's keyring (GNOME Keyring or KWallet); mail and settings to `~/.local/share/mail-labs`. When a new version is out, a bar in the sidebar links to its release; install the new package the same way.

Packages are built by `packaging\build-release.ps1 -Linux`, which runs `packaging/linux/build-packages.sh` on a VM of each distribution.

### Android

`MailLabs-v<version>.apk`, from 0.20.0, for Android 8 and later. Accounts come from Mail Labs on the computer: open Settings, then Accounts, choose Send to phone, and scan the code with the phone on the same Wi-Fi network (the scanner is Google Play services'). It reads, searches, tags, writes and answers mail; the tags are in the menu under the folders, for the account chosen there. The message lists are kept whole on the phone, with the 20 newest messages of each inbox; the others are downloaded when you open them, so searching inside messages finds only those already downloaded (POP accounts download everything). A new version is downloaded by itself on Wi-Fi, and installed when you say so. It has four looks: Mail Labs, Modern (in four colours), iOS and Material, each light and dark. There is no calendar, contacts or settings page on the phone.

It isn't on Google Play, so Android asks once to allow installing from the browser.

## Command line and automation

`mail-labs --do <command> [options]` does things without opening a window, the same on Windows and Linux: it is what scripts, Cron Labs and Stash call. The command is carried out by the Mail Labs that is running (over a local pipe only your user can open); if it isn't running it is started in the notification area first. The answer is plain UTF-8 text on stdout (`--json` where noted), errors on stderr, in English whatever the app's language.

```
mail-labs --do status
mail-labs --do list --unread --since 7d
mail-labs --do send --to ana@northfield.example --subject "Report" --body-file report.txt
Get-Content report.txt | mail-labs --do send --to ana@northfield.example --subject "Report" --body-file -
mail-labs --help
```

On Windows `mail-labs.exe` is a small console program installed next to the app, in `%LOCALAPPDATA%\Programs\ProtagonistLabs\Mail Labs`: PowerShell and cmd wait for it, show what it prints and get its exit code (`$LASTEXITCODE`, `%ERRORLEVEL%`). Call it by its full path (`& "$env:LOCALAPPDATA\Programs\ProtagonistLabs\Mail Labs\mail-labs.exe" --do status`), or tick **Add mail-labs to PATH** in Setup (off unless you tick it; your own PATH only, taken out again by the uninstaller) and open a new console. `MailLabs.exe` itself still accepts `--do …` with the same arguments, for programs that start it and capture its output (Cron Labs, Stash); typed into a console it returns at once, because Windows doesn't make a shell wait for a windowed program. On Linux `mail-labs` is the app itself, on the path.

Wrong arguments (an unknown command or option, a missing value, no selection where one is required, two options that exclude each other) are refused at once with exit 2 and a usage line: Mail Labs is not started for them. `mail-labs --help` (or `--do help`) prints the table below; `mail-labs --version` prints the version, nothing else. `mail-labs.exe` with anything else prints the usage and exits 2: it never opens the window.

Exit codes: **0** done, **1** done with something to report (nothing matched, something skipped), **2** failed (bad arguments, no such account, not sent, Mail Labs couldn't start). Options take their value as the next argument. `--timeout <seconds>` (default 120) bounds the wait.

Which messages (shared by several commands): `--id <n>` (repeatable), or `--search "<text>"` (the search box's syntax: words, `from:` `to:` `subject:` `body:`) or `--saved-search "<name>"`; narrowed by `--account <name or address>`, `--folder <name or path>` (default: every folder but Spam and Trash), `--unread`, `--attachments`, `--since <yyyy-MM-dd or 7d>`; at most `--limit <n>` (500).

| Command | Does | Options | Prints / exit |
|---|---|---|---|
| `send` | Sends a message as Send does: the address's signature for new messages, a copy in Sent, no Undo delay. Waits until the server took it. | `--account`, `--from <identity address>`, `--to` `--cc` `--bcc` (repeatable or comma-separated), `--subject`, `--body <text>` or `--body-file <path>` (UTF-8; `-` reads standard input), `--html`, `--attach <path>` (repeatable), `--template "<name>"`, `--signature "<name>"` (another one from the library), `--no-signature`, `--sign`, `--encrypt` | `Sent to …`; 2 with the reason when it wasn't. Nothing is queued for a retry. With `--sign`/`--encrypt` a missing key or a passphrase not typed in this run is exit 2: it is never sent unprotected instead. |
| `check` | Checks the accounts for new mail now and waits for it. | `--account` | `N new messages`: what arrived since the previous `check` (or since Mail Labs started), also mail the open connection had already brought in; 1 when some accounts couldn't be checked, 2 when none could |
| `list` | Lists the messages. | selection, `--json`, `--sort date\|from\|subject\|size` (pinned first, then newest first; `from` and `subject` A to Z, ignoring Re:/Fwd:; `size` largest first), `--asc` or `--desc` | `id<TAB>date<TAB>from<TAB>subject` per line, the date in local time (`yyyy-MM-dd HH:mm`); `--json`: id, date (UTC, `2026-11-29T10:00:05Z`), account, folder, from, fromName, to, subject, unread, attachments (files that can be saved: a signature isn't one); 1 when none |
| `read` | Prints one message (downloading it if needed). | `--id` (required) | its headers (From, To, Cc, Subject, attachments) and its text; 1 when there is no such message |
| `save-attachments` | Saves the attached files into a folder (downloading the message if needed). | selection, `--to <folder>`, `--types pdf,xlsx`, `--name "{date}-{from}-{name}"` (also `{subject}`), `--mark-read` | one saved path per line; never overwrites (adds ` (2)`); 1 when nothing matched |
| `export` | Writes the messages as files. | selection, `--to <folder or file>`, `--format eml` (one `date-subject.eml` each) or `mbox` (`--to` is the file; messages are added to its end) | the count; 1 when none |
| `apply` | Runs a Quick Step, or a filter's actions, on the messages. | selection (required), `--quick-step "<name>"` or `--filter "<name>"` | the count; 1 when none; 2 when there is no such name |
| `mark` | Marks the messages. | selection (required), one of `--read` `--unread` `--star` `--unstar` | the count |
| `remind` | Sets "Remind me" on messages (a notification at that time, the message marked unread and listed under Reminders), or takes it off. | `--id` (required, repeatable), `--at "yyyy-MM-dd HH:mm"` (local time) or `--clear` | `N set` / `N cleared`; 1 when none of the ids is there |
| `empty` | Empties Trash and/or Spam, for good. | `--trash`, `--spam`, `--account` | the count |
| `status` | Whether Mail Labs is running, its version, data folder and number of accounts. Doesn't start it. | `--json` | 0 |
| `quit` | Closes Mail Labs completely and returns once the process is gone: `mail.db-wal` is merged, the data folder is plain files. Doesn't start it. | | 0 (also when it wasn't running); 2 if it didn't close in time |
| `export-secrets` | Writes the passwords of the mail and calendar accounts as readable JSON. Works without the app. | `--to <file>` | 0; 1 when no account has one |
| `import-secrets` | Reads such a file, stores each password the way this computer keeps them (Windows: encrypted for your user; Linux: the keyring), matched by account id, and deletes the file. Mail Labs must not be running. | `--from <file>` | the count; 2 on a damaged file (nothing changed) |

`MailLabs.exe --tray` (Linux: `mail-labs --tray`) starts Mail Labs in the notification area without showing its window. Problems nobody was there to see (a Cron Labs job that didn't start, passwords that couldn't be imported) are written to `automation.log` in the data folder.

## AI clients (MCP)

`mail-labs --mcp` is a [Model Context Protocol](https://modelcontextprotocol.io) server on standard input and output, for Claude Desktop, Claude Code and other AI clients: add it to the client's MCP servers as the command `mail-labs` with the argument `--mcp` (on Windows the full path of `mail-labs.exe`). It gives the running Mail Labs the commands above, over the same pipe of this user only; nothing listens on the network.

It is off until **Settings → General → Let AI clients (MCP) read and search my mail** is ticked. The tools are `list_messages`, `read_message`, `check_mail`, `mark_messages` and `send_message`; nothing deletes, exports, writes files or runs rules. A message the AI wants to send is shown whole in Mail Labs, and goes only when you press Send there. Or tick **Send the messages AI clients write without asking me each time**: after one confirmation, they go without the dialog.

## Works with Stash and Cron Labs

**Stash (backup).** Passwords don't travel with a copy of the data folder: Windows encrypts them for your user, Linux keeps them in the keyring. A backup that should restore on another computer carries them in one extra file, `secrets.portable.json`, inside the data folder: Stash runs `--do quit`, writes the passwords with `--do export-secrets --to <a temporary file>` (any path; never into the live data folder), puts that file into the archive as `secrets.portable.json` next to a copy of the folder (without `WebView2`), deletes the temporary file and starts Mail Labs again with `--tray`. After a restore nothing else is needed: at its next start Mail Labs finds the file, stores the passwords the way this computer keeps them and deletes it. A damaged file is left alone and reported, and the start goes on. This also works between Windows and Linux: the password fields the other system left in `settings.json` are replaced for every account the file names, and an account it doesn't name just asks for its password. Such a backup contains your mail passwords in readable form: protect it with Stash's backup password. OpenPGP secret keys (`pgp\secring.gpg`) are already protected by their passphrase and travel as files.

**Cron Labs (automation).** Cron Labs' Mail Labs tasks call the commands above. The other way round, filters and Quick Steps have a **Start a Cron Labs job** action when Cron Labs is installed: Mail Labs starts Cron Labs' command line (`cronlabs run <job id> MailId=… MailFrom=… MailFromName=… MailTo=… MailSubject=… MailAccount=… MailFolder=… MailDate=… MailAttachments=… MailPreview=…`, each value its own argument, never through a shell). Those values are whatever the sender wrote: in the job, don't put them unquoted into a command line or script. If the job can't be started (unknown job, service stopped, an account that may not use Cron Labs), what the command line answered is shown under the account and written to `automation.log`; the mail itself is never held up.

On Windows, Mail Labs leaves its card and two small files next to the other Protagonist Labs apps, in `%APPDATA%\ProtagonistLabs` (nothing is sent anywhere, and none of it is written when `MAILLABS_DATA` points elsewhere):

| File | What is in it |
|---|---|
| `apps\maillabs.json` | that Mail Labs is installed: version, program, data folder, how to call it; written at every start |
| `data\maillabs.info.json` | names only (accounts, Quick Steps, filters, saved searches, templates, signatures) for the other apps' pickers; rewritten when one changes |
| `data\maillabs.newmail.json` | the last 200 messages that arrived (id, the time it arrived on this computer in UTC, account, folder, sender, recipients, subject, the first 200 characters, number of attachments, the filters that matched), for Cron Labs' "new mail" trigger. Written only while Cron Labs is installed. Not listed: mail found at an account's first sync, mail in Spam or Trash, from blocked senders, in muted conversations, or held by the Screener. With the Screener on, a first message from someone new (an invoice from a new supplier) is listed when you allow the sender, not when it arrives |

## Not yet

- Sign in with Google works for Gmail (Settings, Accounts, Add account), but Google is still reviewing the app: until it approves, its page warns that the app isn't verified, and at most 100 people can use it. An app password works too, as for Yahoo and iCloud. A build from source has no Google sign-in, only the app password. Outlook.com, Hotmail and Microsoft 365 accept only Microsoft sign-in (OAuth2) for IMAP, POP and SMTP since September 2024, so those accounts can't be added yet.
- Google calendars and contacts can be added on Windows only, through Sign in with Google.
- On Linux: messages can't be dragged onto folders yet (use Move to), Outlook import is Windows only, and updates are installed by hand.
- eM Client's storage isn't documented and wasn't available to test against; its import reads what looks like account rows from its SQLite files. Outlook PST files and Exchange accounts aren't imported (add Exchange/Outlook.com by address).
- S/MIME, newsgroups and feeds.

## Code

| File | What is in it |
|---|---|
| `Store.cs` | the SQLite cache: folders, messages, bodies, full-text index, contacts, events, spam tokens |
| `Sync.cs` | `Mailer` (actions, sending, new-mail processing), `AccountSync` (per-account IMAP/POP loop, IDLE, prefetch), `Autoconfig` |
| `Spam.cs`, `Filters.cs` | the Bayesian filter and Thunderbird's training file; filter matching and Thunderbird's filter file |
| `Import.cs`, `Pim.cs` | Thunderbird / Outlook / eM Client / mbox / eml; vCard and iCalendar |
| `Signatures.cs` | the signature library, defaults per address, the block swapped in a message, Outlook's (Word's) signature files |
| `Html.cs` | previews, search text, the reader page and its security policy, quoting |
| `Theme.cs`, `Updater.cs` | the themes; self-update from GitHub releases |
| `Automation.cs`, `Family.cs` | the command line (`--do`), the pipe to the running app, portable passwords; the card and files shared with the other Protagonist Labs apps, starting Cron Labs jobs |
| `src/MailLabs.Cli` | `mail-labs.exe`, the command line as a console program (Windows): built and published into the app's folder, on the app's runtime |
| `MainWindow*`, `ComposeWindow*`, `SettingsWindow*`, `ImportWindow.cs`, `Dialogs.cs` | the windows |

`packaginguild-release.ps1` builds the installer (`-Publish -Notes "…"` releases it). `dotnet run --project tests/MailLabs.Check` checks the spam filter, filters, Thunderbird prefs/filters/training import, vCard/iCalendar, search and the HTML safety rules, the update feed, and the command line and shared files.

## Licence

MIT, see [LICENSE](LICENSE). The bundled Fluent UI System Icons font is MIT too (Microsoft), see `src/MailLabs.Linux/Assets/LICENSE-FluentSystemIcons.txt`.
