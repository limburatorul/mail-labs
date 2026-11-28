# Mail Labs

A mail client for Windows (WPF, the same "macOS 27" look as Event Labs and Cron Labs): mail, contacts and calendar, built so the window never waits for a server.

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

**Filters and spam**
- Filters like Thunderbird's: conditions (from, to, cc, subject, body, anywhere, attachments, size; contains, is, begins/ends with, regex…), all/any, actions (move, copy, mark read, star, tag, spam, delete, stop). They run on new mail, or on a folder on demand.
- Adaptive spam filter (Bayesian, Robinson–Fisher, like Thunderbird's): learns from Spam / Not spam.

**Import**
- Thunderbird: accounts (IMAP, POP, Local Folders), local mail (mbox, with read/replied/starred marks), filters (`msgFilterRules.dat`), address books, local calendar, spam training (`training.dat`).
- Outlook (classic): POP/IMAP accounts from the registry, with their passwords when Windows can decrypt them.
- eM Client: best effort (see below).
- Any app: `.mbox` and `.eml` files; `.vcf` contacts; `.ics` calendars (also by drag & drop).

**Contacts and calendar**: an address book (vCard import/export) and a month calendar with events, reminders 15 minutes before, and .ics import/export.

**Themes**: Follow Windows, Light, Dark, Midnight, Graphite, Forest, Ocean, Rose, Lavender, Sand (Settings › Appearance), switched live.

## Install and updates

Download `MailLabs-v<version>-setup.exe` from [Releases](https://github.com/limburatorul/mail-labs/releases). It installs for the current Windows user (no administrator rights), adds Mail Labs to Windows' Default apps for mailto: links, and uninstalls cleanly; your mail and settings stay in `%APPDATA%`.

Mail Labs checks this repository's latest release at start and every hour. An update shows in the sidebar; Install downloads it, checks its size and SHA-256 against the release's `latest.json`, and restarts into the new version.

Data lives in `%APPDATA%\ProtagonistLabs\Mail Labs` (`mail.db`, `settings.json`; passwords encrypted with Windows for your user). `MAILLABS_DATA=<folder>` runs it on another folder, for testing.

## Not yet

- OAuth sign-in for Gmail / Outlook.com: use an app password for now.
- CardDAV / CalDAV sync; repeating events show only their first occurrence.
- eM Client's storage isn't documented and wasn't available to test against; its import reads what looks like account rows from its SQLite files. Outlook PST files and Exchange accounts aren't imported (add Exchange/Outlook.com by address).
- Translations (only English so far), OpenPGP / S/MIME, newsgroups and feeds.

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
