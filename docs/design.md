# Mail Labs design

Apple's design language, as the Windows app (WPF) does it. The Linux app (Avalonia) follows the same tokens and rules;
the colours come from the shared `Palette` (src/MailLabs.Core/Palette.cs), the reader page from the shared `Html.cs`.
Windows sources: `src/MailLabs/App.xaml` (styles), `src/MailLabs/Theme.cs` (colours and shadows per theme).

## Principles

- Panels are separate rounded cards floating on the window ground, lifted by shadow, not by borders or transparency.
- No coloured stripes anywhere: no side bars on notices, rows, events or selection. Severity is a tint plus an icon's colour; a data colour (colour rule, calendar) is a small dot.
- Selection is a soft tint of the accent on a rounded row; hover is quieter than selection; both visible in every theme.
- Restraint: no gradients or glows that mean nothing, no accent stripes, short plain copy, no em dashes in UI text.
- Feedback on press, instantly. Transitions 120 to 200 ms, ease-out, and none when the system turns animations off.

## Colour tokens (Theme.cs derives them from the palette's four values)

| Token | Light | Dark | Use |
| --- | --- | --- | --- |
| Ground | palette Ground (light #E8EBF0) | palette Ground (dark #161618) | window background behind the cards |
| Glass / ReaderCard | palette Card (#FFFFFF) | palette Card (dark #28282B) | cards, opaque |
| GlassStrong | #FFFFFF | Card + 7% white | popups, menus, dialogs, undo capsule |
| Raised | #FFFFFF | Card + 20% white | the chosen segment of a segmented control |
| Text0 / Text1 / Text2 | #1D1D1F / 74% black / 60% black | #F5F5F7 / 80% white / 60% white | primary, secondary, tertiary text |
| Hairline | 9% black | 10% white | dividers |
| Well | 6% black | 8% white | wells of segmented controls, chips, badges |
| Capsule | 6% black | 8% white | plain pill buttons |
| RowHover / HoverFill / PressFill | 4% / 8% / 14% black | 6% / 12% / 20% white | hover on rows / hover on buttons / pressed |
| AccentTint / AccentTintHover | accent at 15% / 22% | accent at 28% / 36% | selection, info notices |
| AccentText | accent 25% darker | accent 35% lighter | text on AccentTint |
| FocusBrush | accent at 70% | accent (25% lighter) at 70% | keyboard focus ring |
| Danger / DangerTint | #D70015 / 9% | #FF6B63 / 16% | destructive, danger notices |
| Amber / AmberTint | #A05A00 / #E0A000 at 12% | #FFB340 / 14% | warnings |
| Star | #E08A00 | #FFB340 | the star (flag) |
| ScrollThumb / ScrollThumbHover | 30% / 50% black | 35% / 55% white | scroll thumb |
| GlassEdge | transparent | white 14% at top to 5% at bottom | 1 px edge light on dark cards |
| ShadowRing | 6% black | 35% black | 1 px ring that carries the contact shadow |

Palette (Ground, Card): light #E8EBF0/#FFFFFF, ocean #DCEAEB/#FFFFFF, rose #F1E3E7/#FFFFFF, lavender #E7E3F5/#FFFFFF,
sand #ECE5D9/#FFFFFF, dark #161618/#28282B, midnight #0B1120/#172036, graphite #1A1B1E/#2A2B2F, forest #0E1713/#1A2922.
No colour outside the palette except data colours (tag colours, colour rules, calendar colours), white text on the accent, and the folder label on rows (#1D1D1F on the bright colour chosen in Settings, yellow #FFD60A at first; `FolderLabel` in Palette.cs).

## Elevation (shadows)

Always two shadows, black, straight down (direction 270): a wide soft ambient one and a tight contact one. They are drawn by
empty layers behind the content, never on an element that holds text. Dark themes multiply opacity by 3.6 (capped 0.6)
because black barely reads on a dark ground, and add the GlassEdge light on top of the card.

| Level | Used for | Ambient (blur, offset, opacity light) | Contact |
| --- | --- | --- | --- |
| 1 | cards on the window | 30, 8, 0.10 | 3, 1, 0.10 |
| 2 | popups, context menus, contact card, address suggestions, undo capsule | 36, 12, 0.12 | 5, 1, 0.10 |
| 3 | dialogs (Ask, passphrase) | 56, 20, 0.16 | 8, 2, 0.12 |
| Lift | raised segment, checked chip | 8, 2, 0.10 | contact of level 1 |

Performance: the card's shadow layers sit in one Grid with `CacheMode = BitmapCache`, so content scrolling in front of the
card never re-runs the blur. Popups and dialogs are small and short-lived, no cache. In Avalonia use `BoxShadow`
on a Border behind the content, e.g. level 1 = `0 8 30 0 #1A000000, 0 1 3 0 #1A000000` (BoxShadow blur is roughly the
WPF BlurRadius), and keep it off the scrolling content.

## Shape (radii)

Concentric: an inner radius is the outer radius minus the padding between them.

| Element | Radius |
| --- | --- |
| Card (sidebar, list, reader, settings, compose, dialog content) | 16 |
| Popup, context menu, notice in the reader page | 12 |
| Notice in the window, list of found accounts | 10 |
| Undo bar | 14 (a button's 6 + 8 around it) |
| Rail button | 10 |
| Row (message, folder, sidebar item, conversation row), well of a segmented control, attachment chip, quick actions | 8 |
| Button, icon button, chip, segment, text field, combo box | 6 (`ControlCornerRadius`, one value for all) |
| Tag, small badge | 5 to 8 |
| Scroll thumb | capsule: half the short side (never a fixed large number: WPF draws that as an ellipse) |

## Spacing (4/8 grid)

- Window gutter 12 on every side; 12 between cards (the splitters are 12 wide and show a grip only on hover).
- The rail: 12 from the window edge, 44 px buttons, 12 to the first card.
- Card padding: 8 for lists (rows inset 8, radius 8 = 16 - 8), 10 for the sidebar, 16 for forms and settings, 20 for dialogs, 22/28 for reading panes.
- Rows: message rows 12 x 9 padding, 2 px apart; sidebar rows 10 x 6.
- Notices: padding 12, 8; 8 apart; icon 15 px with 10 to the text.

## Type (Segoe UI Variable; on Linux the system UI font)

| Style | Size / weight | Use |
| --- | --- | --- |
| Large title | 20 semibold, Display | view titles (Contacts, Tasks, month), reader subject, dialog titles |
| Title | 15 semibold, Display | list title, section titles |
| Headline | 13.5 semibold | sender in the message list |
| Body | 13 regular | everything else; subject, semibold when unread |
| Callout | 12 to 12.5 | preview line, hints, labels, notice text |
| Caption | 11 | badges, tags, counts |

Text colours: Text0 for primary, Text2 for secondary lines and times. Times right-aligned on the sender's line.

## Components

- Buttons: Pill (Capsule fill), PrimaryPill (accent, white semibold), DangerPill (Danger text), DangerFill (red, for the answer that destroys). Hover and press lay a shade over the fill (HoverFill, then PressFill), so a pill given another fill (Raised inside notices) still answers.
- Icon buttons: radius 6, transparent, HoverFill on hover, PressFill on press.
- Segmented control: a Well (radius 8, padding 2); the chosen segment is a Raised block (radius 6) with the Lift shadow and the ring; its text Text0 semibold, others Text1. The well is inset (flat fill), the segment floats. When another is chosen the block slides there from the old one, under the words, changing its width on the way (`Motion.Base`; `Motion.Slides`, on Linux `Motion`'s class handler). Settings' tabs and sub-tabs use it.
- Chips (quick filters, Sign, Encrypt): Well fill, radius 6; on = accent fill, white text, Lift shadow behind.
- Message row: unread dot (8 px, accent) in a 14 px left column; sender semibold; subject (semibold when unread); preview in Text2; time right; colour rule as an 8 px dot before the time; status icons (note, replied, clip, star, pin) under the time; tags as small filled capsules before the preview.
- Selection: AccentTint on a radius 8 row; AccentTintHover when hovered while selected; sidebar text turns AccentText.
- Notices (screener, blocked pictures, spam, links off, PGP, invitation, reader-page warnings): tinted rounded block with a level icon; Info = AccentTint + accent icon, Warning = AmberTint + amber icon, Danger = DangerTint + red icon; text Text0; buttons inside are Raised pills.
- Scroll bars: a 14 px lane of their own beside the content (never over rows), no track, no arrows; thumb 6 px wide, 10 px while the pointer is in the lane (120 ms ease-out), at least 32 px long, radius half its width.
- Text fields and combo boxes: radius 6, a hairline all round (21% black / 16% white), the accent all round when focused.
- Context menus and popups: GlassStrong surface, radius 12, level 2 shadow, 4 px inner padding.
- Focus: a 2 px FocusBrush ring 3 px outside the control (radius 9, or 11 for rows); keyboard focus only.
- Splitters between cards: invisible; resize cursor; a 4 x 40 grip appears on hover.

## Motion

`Motion.Fast` 120 ms (chevrons, scroll thumb), `Motion.Base` 200 ms (undo capsule rises 16 px and fades in), ease-out
(cubic). Both are zero when Windows' "Animation effects" is off (`SystemParameters.ClientAreaAnimation`); on Linux use
the desktop's reduce-motion / `gtk-enable-animations` setting. Presses have no animation: the shade appears at once.

## Skeletons (loading placeholders)

Where something visibly waits, a placeholder in its shape: soft capsules in the Hairline tone (on the white reader page,
9% black in every theme), a light band drifting across every 1.6 s, still when animations are off. It shows only when the
wait passes 150 ms, so a fast load never flickers, fades in over `Motion.Fast` and cross-fades to the content over
`Motion.Base` (at once with animations off). It never takes focus or clicks; screen readers hear "Loading…" (a ProgressBar
peer, live region polite; on the page `role="status"`).

- Message list: 9 rows shaped like mail (sender and time, subject, preview), when a folder, a search or Senders loads into
  an empty list. A list that already shows rows keeps them until the new ones come.
- Reader: lines of text in the page's place while a message's body is slow to come. Once the page has been shown, the
  skeleton is a page itself (`Html.LoadingPage`, served at mail.local/loading) and the message's page fades in over it: a
  web view hidden and shown again would show its old frame first. Before the first page (the browser still starting) it
  is drawn on the white backing under the hidden web view. The header is not skeletonised: it comes from the list at once.
- Folder tree: four folder rows under a new account until the server has listed its folders (or reports a problem).
  A long sync is not a skeleton: under the account's name a line says how far it is in numbers ("4,750 of 8,300 · message
  list (Inbox)" while senders and subjects are read, then "1,750 of 8,300 · downloading messages"), with a thin bar under
  it named by that line for screen readers. The total is what the server counted (one STATUS per folder, first sync
  only); if it refuses, the line has no total and the bar no length. An ordinary check shows neither.
- Linux (`Skeleton` in App.axaml.cs): the same shapes, places and timing; the bars pulse (opacity 1 to 0.55) instead
  of the band, still when GNOME/Cinnamon animations are off. Its reader web view is made with the first page, so before
  that the skeleton is on the backing; with a web view it becomes the page, as on Windows. Senders has its own list there.
- Not used where data is instant from the local database (measured on 60 000 messages: contact card 60 ms, calendar
  month 30 ms, attachments 1 ms; Senders 115 ms and a big folder or search 300+ ms, which the list skeleton covers).

## The reader page (Html.cs, shared)

- Font: `'Segoe UI Variable Text','Segoe UI',system-ui,Cantarell,'Noto Sans',sans-serif`, 14 px / 1.55, #1D1D1F.
- Margins 20 / 28 / 32 (top, sides, bottom: the bottom keeps the last line clear of the rounded corner). Plain-text mail is held to 46 em.
- Quotes: no side rule; a quiet block, 4% black, radius 10, padding 8 x 14, text #48484A.
- Notices: flex row, inline SVG icon (circle i, triangle !, circle !) in the level colour, tint background, radius 12, padding 10 x 14, 13 px text in #1D1D1F. No border.

## Web views and rounded cards (airspace)

A web view is a native window drawn over the toolkit, so a card's rounded clip does not cut it and its corners poke out
square. Windows: `WebCorners.Radius` (Editor.cs) gives the WebView2's HWND a window region with the corners cut round,
in device pixels, rebuilt on every size and DPI change; the region's edge is not antialiased, so the region radius is
18 (2 more than the card) and a white rounded Border (radius 0,0,16,16) sits behind the web view: the smooth corner that
shows is the toolkit's. The signature editor in Settings uses radius 6 inside its framed box. The compose editor does not
touch a rounded corner (the bottom bar is below it).

A web view that has drawn nothing yet shows a black box (#121212), so every one stays hidden over a white backing until
its first page has loaded; the reader's browser starts when the window is first on screen and loads an empty page while
nobody looks. Their pages are only ever mail.local, so SmartScreen's reputation check is off for them: it looked up every
mail.local address and each load waited about 2 s for the answer (the first message's 2 s were the black box).

Linux (Avalonia `NativeWebView`, also a native child window): the reader uses the inset below (MainWindow.axaml, WebHost). Either keep the web view inset from the
rounded corners (bottom margin = card radius, 16) over a white Border with `CornerRadius="0,0,16,16"` so the card's own
smooth corner shows below the page, or shape the native window (X11 SHAPE extension, `XShapeCombineRectangles` with the
corner pixels removed; on Wayland/GTK an input/opaque region is not enough, so prefer the inset). Check all four corners of
the reader card, at 100 % and at a fractional scale, light and dark, and that the page still scrolls to its last line.

## Linux (Avalonia) notes

- Tokens and shadows: `AppTheme.cs`, the same values as `Theme.cs`; each elevation is one `BoxShadows` resource
  (`Elevation1/2/3`, `Lift`): the 1 px ring as a spread shadow, then contact, then ambient. Styles: `App.axaml`
  (`Border.card`, `.popup`, `.dialog`, `.notice`, `.well`; `Button.pill`, `.icon`; `ToggleButton.chip`; `RadioButton.segment`).
- Popups and menus draw their shadow inside their own window (a margin around the surface), so `PopupRoot` asks for a
  transparent window; a desktop without a compositor shows that margin black.
- Scroll bars: our own `ScrollBar` theme. Fluent's scroll viewer spans the content under the bar from its template; a
  plain style loses to a template value, so the style that gives the content its own column has a `:not()` to make it a
  style trigger. Lists, trees and scroll viewers don't clip, so the lane can reach into the card's padding.
- A `{DynamicResource}` on an element of a data template loses to a style: give such an element a class instead.
- Motion: `Motion.Fast/Base` read GNOME's or Cinnamon's `enable-animations` once (gsettings); zero when off.
