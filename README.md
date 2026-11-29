# Mail Labs

A mail client for Windows and Linux (the same "macOS 27" look as Event Labs and Cron Labs): mail, contacts and calendar, built so the window never waits for a server. Windows uses WPF; Linux uses Avalonia with WebKitGTK; both share one core (`src/MailLabs.Core`).

## What it does

**Mail**
- IMAP (with IDLE: new mail shows up within seconds), POP3, SMTP. Several accounts, a unified inbox, Unread and Starred views.
- Everything is cached locally in SQLite: the list opens instantly and scrolls smoothly with 100,000+ messages, and mail you have read stays readable offline. Recent inbox and sent bodies download in the background.
- Actions (read, star, move, delete, spam, tags) apply to the list at once and go to the server in the background; if the server refuses, they are undone.
- Full-text search across every folder, accents ignored (`sedinta` finds "Ședință"), with `from:` `to:` `subject:` `body:`. Quick filters: unread, starred, with attachments.
- Reader: HTML mail with scripts off and remote images blocked until you allow them (per message, or always for a sender). Links show where they go and open in the browser; links in Spam don't open. Conversation strip, attachments (open/save, marked as downloaded from the internet), calendar invitations ("Add to calendar"), view source, print, save as .eml.
- Compose: rich text (bold, lists, quote, links, pictures), reply/reply all/forward with the original quoted, attachments by button or drag & drop, address completion from contacts and from people you write to, drafts, signatures.
- Folders: drag messages onto them, Move to / Tag menus, Archive, Empty Trash/Spam, mark all read.
- Thunderbird-style keyboard: Ctrl+N, Ctrl+R, Ctrl+Shift+R, Ctrl+L, Del, M, S, J / Shift+J, A, Enter, Ctrl+K, F5.
- Notification-area icon with new-mail notifications; can be the default mail app (mailto: links).

**Sending and following up**
- Undo send: a message waits 10 seconds (5 to 30, or off) with an Undo capsule; Undo opens it again as it was.
- Send later from the arrow next to Send (in an hour, tomorrow morning, Monday morning, any time). Scheduled mail is listed under Scheduled, where it can be opened, changed or cancelled. It goes out while Mail Labs runs (it stays in the notification area); anything due while it was closed goes at the next start.
- Remind me if nobody replies (1 day, 3 days, a week): a notification when no answer came, and an Awaiting reply list.
- Templates: whole messages (subject, recipients, text, attachments) with placeholders such as {first name} and {date}; Quick text for short snippets.
- Identities: several From addresses per account, each with its own name, signature and Reply-To; replies pick the address the mail was sent to.
- A check before sending: a recipient you've never written to whose domain looks like one you know (gmial.com) is pointed out.

**Inbox tools**
- Snooze (Later today, Tomorrow, This weekend, Next week, any time): the message leaves the list and comes back unread at that time.
- Pin to top (P). Quick actions on hover: archive, snooze, read/unread, pin, delete.
- One-click unsubscribe (RFC 8058) when the sender allows it, otherwise by mail or on their page.
- Tracking pixels stay blocked even when a sender's images are allowed, and the message says so.
- Optional inbox categories: People, Newsletters, Notifications (Settings > General).
- Conversations grouped per folder, with a compact conversation bar.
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
- Adaptive spam filter (Bayesian, Robinson–Fisher, like Thunderbird's): learns from Spam / Not spam.

**Import**
- Thunderbird: accounts (IMAP, POP, Local Folders), local mail (mbox, with read/replied/starred marks), filters (`msgFilterRules.dat`), address books, local calendar, spam training (`training.dat`).
- Outlook (classic): POP/IMAP accounts from the registry, with their passwords when Windows can decrypt them.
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

## Not yet

- OAuth sign-in for Gmail / Outlook.com: use an app password for now.
- Google calendars and contacts: Google requires OAuth for CalDAV/CardDAV, which Mail Labs doesn't do yet.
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
| `Html.cs` | previews, search text, the reader page and its security policy, quoting |
| `Theme.cs`, `Updater.cs` | the themes; self-update from GitHub releases |
| `MainWindow*`, `ComposeWindow*`, `SettingsWindow*`, `ImportWindow.cs`, `Dialogs.cs` | the windows |

`packaginguild-release.ps1` builds the installer (`-Publish -Notes "…"` releases it). `dotnet run --project tests/MailLabs.Check` checks the spam filter, filters, Thunderbird prefs/filters/training import, vCard/iCalendar, search and the HTML safety rules and the update feed.

## Licence

MIT, see [LICENSE](LICENSE). The bundled Fluent UI System Icons font is MIT too (Microsoft), see `src/MailLabs.Linux/Assets/LICENSE-FluentSystemIcons.txt`.
