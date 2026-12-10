# Client

The client is a WPF app (`ModsDude.Client.Wpf`) on top of a UI-free core (`ModsDude.Client.Core`).
Game adapters, stores, sync, import and savegames are covered on their own pages. This page covers the
app around them.

## How it works

### Installs and startup

Velopack installs the app per user. `Program.Main` runs Velopack's hooks before WPF starts.

- Each environment gets its own data folder (`ModsDude.<Env>`, with production as plain `ModsDude`).
  State, logs, the image cache and the refresh token live there. Each disk's default content store is
  `<disk>\ModsDude[.<Env>]\store`. The environment comes from `DOTNET_ENVIRONMENT`, falling back to the
  build configuration, because WPF has no launch profiles.
- The Velopack package ID (`ModsDude.Client`) differs from the data folder on purpose, so uninstalling
  keeps the user's data. The uninstall hook removes only what the app left outside its folders: the
  start-with-Windows entries, the AUMID registry key and the Start Menu shortcut.
- Startup sweeps crash leftovers (staging folders, temporary files) and signs in silently. If startup
  fails, a plain message box explains it, because the window may not exist yet.
- Logs go to rolling files in the data folder.

### Updates

`AppUpdater` checks for updates 20 seconds after start and every 4 hours, and downloads them on its own.
It never restarts a running app by itself: an "update ready" notice offers to restart, and otherwise the
update is applied at the next start, before any window shows. Once the server is on a newer build, the
client checks every minute. When CI posts an update announcement, open clients show a notice that the
server is about to move on. A client on another build than the server gets a full-window overlay (see
[Server](server.md#build-match)): "please update" when the client is behind, or "the server is out of
date" when the server is.

Releases are unsigned, because code signing isn't available to an individual in the EU. Windows toasts
need a Start Menu shortcut carrying the app's AUMID (`ModsDude`), which the installer creates.

### Shell and navigation

The main window has an icon **rail**:

- Home
- repos, grouped by game
- Join or create
- Archive
- Settings
- Account

A repo has sections (Overview, Admin, Members, Mods, Savegames, Archive) and a list of its profiles. Mods
and Savegames are left out when the adapter doesn't support them. A profile is a mod list, so only a game
with mods has profiles (`HasProfiles`, derived from `CanSupportMods`). Without them, the repo page has no
profile list, the Overview no profile count or members' profiles, and the Archive no archived profiles.
Connect game and the game page are sub-pages of Overview. Settings has the same header and sidebar
as a repo, with two pages: General and Storage (see [Sync](sync.md#store-usage)). A profile has tabs:
Overview, Mods (the editor, or a read-only list for guests) and History.

- `NavigationManager` builds pages lazily when they are selected. Sub-pages use `Parent` and `GoBack`.
- A form page with unsaved changes takes a navigation lock (`INavigationLockService`). Leaving it asks
  whether to discard the changes. Settings General and Storage, repo Admin, Members, Connect game, the
  game page's folders, Manage profile and Create repo work this way.
- Entries the user's level doesn't allow are **disabled with a tooltip, not hidden**
  (`MenuItemViewModel.Restrict`).
- Home lists every game: the games the user's repos are about, plus any game connected on this machine
  that no repo of theirs is about ("No repo you are in"). Each game's repos sit under it, with friends'
  activity grouped by profile. Each repo row offers one next step: Connect game, Apply (nothing applied
  yet), Review (drifted; opens the mod editor like the notice), "Update to revision N" (every drifted
  folder only behind its profile, `RevisionGap`) or Open profile.

### Game page

Each connected game has its own page (`GamePageViewModel`). It is the one place a game is configured,
checked again and disconnected. It needs no repo, so it opens for a game whose repos are all gone.

- Reached from the game's heading on Home, the heading of a repo Overview's "This machine" card, and
  the notices about a game you can only reach through a repo you are not in ("Open game"). From Home
  and notices it opens under Home; from a repo it opens under that repo's Overview.
- **This machine**: running, the profile it follows and in which repo, every folder with its drift, and
  the savegame holding the mod folder. Actions: Deactivate, Check again, Disconnect.
- **Folders**: the local settings form, saved in place. Only for a game with local settings and a repo
  this account is in for it, since the adapter that reads the form comes from a repo.
- **Checked-out savegames**: every save the game holds, with its repo. A save from a repo you are in
  offers Open (its row in that repo). One from a repo you are not in offers Stop tracking.
- **Repos**: the repos this account is in for the game, or "None you are in".
- The repo Overview's card shows the same summary (`GameStatusViewModel`) with Connect game and
  Deactivate, and Check again only for a game that connects by itself and was not found.
- **Disconnect** (`GameDisconnectFlow`) forgets the game's settings and profile; nothing on disk changes.
  Saves from repos you are in refuse it ("Check it in first."). Saves from repos you are not in are
  named in the confirmation and let go with the game: their slots stay as they are and are no longer
  tracked, so a later write into one asks first and recycles it like any unrecognised save.
  `GameRepository.Delete` takes the set the user confirmed, so a save checked out in between still
  refuses it.
- Names sort naturally (`Mod 2` before `Mod 10`), but only names people read; machine data sorts
  ordinally.

### Look and layers

The app is dark only, with its own palette and an orange accent. The UI is built in layers, each a step
lighter than the one under it:

| Layer | What is on it |
|---|---|
| Window | Title bar and rail |
| Shell | A repo's or Settings' header and sidebar, a sheet with a rounded top-left corner |
| Content | The page, a pane with a rounded top-left corner and a shadow to the left |
| Card | The groups on a page |

Lists, search fields and fact lists are inset wells sunk into a card or a page. A page's actions sit in
a footer strip along its foot. Pages without a sidebar (Home, Account, Archive, Join or create)
lay their pane straight on the window.

- `Palette.xaml` holds every colour, brush and corner radius. XAML uses its brushes or the Fluent theme's.
- `FluentPalette.xaml` redefines the Fluent theme's brushes from the palette, so the theme's own
  controls use it too. It is generated by `scripts/fluent-palette.ps1`; rerun it after changing the map
  in the script or moving to a new WPF release.
- The server's account and admin pages use the same palette. `scripts/web-palette.ps1` writes it to
  `Shared/_Palette.cshtml` as CSS custom properties; rerun it after changing `Palette.xaml`.
- `Surfaces.xaml` has a style per layer: `ShellSheet`, `ContentPane`, `PagePane`, `PageBody`,
  `PageFooter`, `Card`, `InsetWell`, `ModalSurface`, `ModalFooter`, `PopupSurface`, `FloatingSurface`.
- `Surface` is a border that draws its own soft shadow, or the accent's glow under primary buttons and
  the selected tab. Only its own shape takes clicks; the shadow does not.
- Cards, inset wells and modals clip their content to their rounded corners (`RoundedClip`), so rows
  and footers that run to the edge follow the curve.
- Chips are stadiums: their corner radius is half their height (`PillRadiusConverter`).
- A segmented control (a list's sort keys) is a row of `SegmentChip`s in an `InsetWell`: rounded
  rectangles whose corners run parallel to the well's (`SegmentCornerRadius`). The chosen segment is
  lifted on a raised fill with a small shadow rather than tinted.
- Chosen things wear the accent's tint: the open rail and sidebar entry, filter and source chips,
  picked mod rows, the chosen row of a `ListRow` list (`SlotList`, the Savegames page). Status badges are
  tints of their state's colour.
- Mod lists light up the whole row on hover, the controls at its end included, and divide rows across
  their whole width. The hover and divider are drawn by the list's item container: `ModRow`
  (`ModList`) where rows are picked, `ReadOnlyModRow` (`ReadOnlyModList`, in `Mods/ModListItem.xaml`)
  where they are only read.

### Kept-alive pages

The profile mod list editor is the one page that implements `IRetainablePage`. Instead of locking
navigation, it is kept alive, hidden, while it holds unsaved work or a save in flight (`RetainedPages`).
Coming back finds it as it was. The profile's Mods tab and its row in the repo's profile list show an
attention dot. Kept pages are listed when quitting or switching user.

### Feedback channels

Each kind of feedback has one channel, as set out in [CLAUDE.md](../CLAUDE.md#uiux):

| Channel | Used for | Implementation |
| --- | --- | --- |
| Inline | Expected failures where the user acted (validation, conflict) | On the form or page |
| Error modal | Something broke while the user was doing it | `IErrorReporter`. Showing it also logs it |
| Notice | A problem in the background that lasts until resolved | Notice column (`NoticeBuilder`, `NoticeCenterViewModel`) |
| Toast | A finished action, foreground or background, with optional undo | `IToastService` |
| Confirmation | Destructive actions, naming what is lost | `ConfirmLossModal` and friends |
| Offline state | Server unreachable | Full-window overlay |
| Progress strip | Long operations | `BackgroundTaskViewModel` |

**Notices** are built from the current state by small pure builders, which `NoticeCenterViewModel`
combines:

| Builder | Notices |
| --- | --- |
| `NoticeBuilder` | Drift, locked mods, savegames, unreachable games and repos, content store corruption |
| `ConnectionRetry` | Sign-in retries |
| `BackgroundProblemSource` | Background failures (image upload, image display, rows, downloading ahead) |
| `UpdateNotice`, `UpdateAnnouncementNotice` | An update ready, the server about to move on |
| `UnsupportedRepoNotice` | A repo this build can't open |
| `FriendActivityRules` | Friend activity |

The column shows up to six cards, with the rest behind "N more":

- One notice is one problem, with one remedy.
- Dismissing a notice is per notice and remembered, in memory, against what the notice says
  (`DismissalLedger`). If the notice changes, or goes away and comes back, it shows again. Dismissals
  are cleared on restart and user switch.
- Collapsing the column is not dismissing. New, unseen notices reopen it.
- The column (`NoticeColumn`) is a layer over the page's right edge, headed by a count per severity.
  A card shows its severity as a bar down its left edge and a tile beside its headline
  (`NoticeTemplates.xaml`). Collapsed, it becomes a rail (`NoticeRail`): an edge in the worst
  severity's colour and the same counts, rotated.
- Background failures that would otherwise be swallowed are counted, one notice per kind. Dismissing
  them gives a 10-minute cooldown, shared by all of them. Downloading ahead sets its count outright
  (`SetCount`): the files waiting to be tried again, so the notice goes once they succeed.

**Modals** stack. Enter presses the dialog's own command.

- Escape declines only where declining has no side effect: the modal closes and nothing else happens,
  even for a destructive confirmation.
- Where declining is itself a decision the caller acts on, Escape does nothing and only that button gives
  the answer: Skip, Stop and Leave out during import, and Load theirs on a stale profile save.
- A modal whose Escape changes nothing and loses no typed input or unsaved edits is dismissable: a × in
  its top-right corner and a click on the scrim around it do what Escape does. The shell draws the ×,
  and the modal's header keeps room for it.
- Ctrl+F goes to the modal, never to the page behind. The mod details modal uses it to find in the
  description.

**The progress strip** shows one task at a time, paged, without jumping to new tasks on its own. When the
Cancel button on screen starts belonging to another task, it ignores clicks for a second, so a
double-click doesn't cancel the wrong task. Rows may also show their own progress.

### Running in the background

Downloading ahead (see [Sync](sync.md#downloading-ahead)) runs whether the window is shown or not. Its
tasks in the progress strip come from `DownloadAheadReporter`, which starts and stops the service. A metered
connection is read from Windows (`WindowsNetworkCostMonitor`) and pauses it.

Closing the window hides it to the tray when the close-to-tray setting is on (the default) and the tray
icon exists; a hidden window with no icon would be unreachable. In the tray:

- `DriftBackstop` keeps drift checks going.
- `PlaySessionWatch` notices a game exiting.
- `PlaySessionWatcher` notices a game starting (`GameRunningMonitor.Poll`, every 10 seconds; a game
  already running when the app starts, or connected while it runs, is not a start).

Windows toasts are sent per kind, each switchable in Settings: drift, drift on game start, check-in
reminders, finished actions, friend activity. All of them show only while the window isn't in front.

- Drift: critical and warning notices become one digest toast, replaced whenever a new one appears.
  Each notice is announced once per run.
- Drift on game start: the server's changes are read (`ChangeWatcher.PollNowAsync`) and a full drift
  check runs, then one toast names every critical and warning notice about that game, announced before
  or not. The digest says nothing about that game meanwhile, and doesn't repeat what the reminder
  named. Unchecked-in play in the running game is left to the check-in reminder.

Clicking a toast never applies anything; it opens the app, on the notice where the toast names one.

### Offline state and reconnecting

The app is useless without the server, so it never falls back to cached data.

- `ConnectionRetry` keeps retrying sign-in and the first load, with backoff. A sign-in outage is a
  notice that can't be dismissed. A server outage is the offline state.
- The offline overlay blocks server-backed actions. `ServerReconnect` and `ReconnectWatcher` notice
  when the server answers again, and rebuild the open page.
- While offline, connection failures don't open the error modal.
- Other full-window overlays cover the build mismatch, a blocked account and a sign-in that needs the
  user.

### Keeping data current

Server data lives in **stores** (`RepoStore`, `ProfileStore`, `ModStore`, `SavegameStore`, ...). Pages
read lists from stores rather than calling the API to refresh themselves. A store load is a promise
(`StoreLoads`), so several readers share one request.

- `ProfileStore` and `SavegameStore` hold each repo's archived list beside its live one. An archived list
  is read only once something asks for it (the Archive page, a link into an archived profile), and is
  then read again with the live one.
- `IProfileStore.Reread` and `ISavegameStore.Reread` fire after every read of a repo's profiles or live
  savegames, changed or not. Detail data beside the list that can move without the list changing reads
  again then: the profile history and the savegame timeline.
- The mod list editor keeps the head revision and ignore list version its draft was read from
  (`ProfileEditorBasis`). When the store's profile moves past either, a clean draft reloads by itself and
  a draft with unsaved changes shows "Changed elsewhere" with Reload, which asks first.

`ChangePoll` polls `GET changes` a minute after the previous poll finished, whether or not the window is
visible, and not while offline. It re-reads only the loaded stores whose counters moved. A poll where any
read failed keeps the old counters, so the next poll tries again. It also reads the profiles and
savegames that local drift checks depend on, even when no page holds them. That is how a user hears that
their save was taken over.

`RepoStore` lists a repo whose adapter this build doesn't have, or whose base settings it can't read, in
`UnsupportedRepos` instead of `Repos`. It can't be opened, and it still counts as a repo this account is
in, so its local state isn't treated as belonging to a gone repo.

`ObservableCollectionSynchronizer` updates bound collections in place, so selection and scroll survive
a refresh. `LatestLoad` drops results from superseded selection-driven loads.

Histories (a profile's revisions, a savegame's timeline) are read a page at a time, newest first,
through `OlderPages`. Its "Load older" control (`SharedTemplates.xaml`) sits at the foot of the list:

- Load older adds the next older page below the rows shown. Selection, picks and scroll stay.
- A reload reads from the top again, down to the depth already read.
- A link to a profile revision that isn't read yet reads on until it is.
- Pruning, selecting what's deletable and comparing work on the revisions read so far.
- The savegame timeline merges two logs, snapshots and checkouts (`SavegameTimeline`). It shows only
  moments both logs have been read past, so reading further only adds rows older than those shown.
- `RepoSavegamesPageViewModel.ReloadTimelineAsync` is where the timeline is read. A reload keeps the
  selected entry where it is still there.

Server errors are matched by problem type, never by status code.

### Sessions, quitting and switching user

`SessionWork` owns one cancellation for all long-running work in the current session.

- **Quitting.** The close button (when not hiding to the tray), the tray menu, the Settings Quit and
  Restart buttons and restarting for an update all go through one exit path (`AppLifetime`). If work is
  running, unsaved changes exist or pages are kept alive, one confirmation lists them. Confirming stops
  all work (waiting up to 15 seconds), reports this user as offline, and exits. While work is at stake,
  Windows shutdown is blocked with a reason.
- **Switching user.** `AccountSwitcher` opens the browser sign-in first. Only once the new account is
  confirmed does it ask the same question and stop the work. If the work doesn't stop within 15 seconds,
  the switch is refused. The old session is never dropped before the new one exists. A refused switch
  revokes the new sign-in's refresh token. User-scoped services
  (`IUserScopedState`) are rebuilt.
- **Sign-in.** The authorization code flow with PKCE, in the system browser, with the redirect received on
  a loopback port (`InteractiveSignIn`). The browser opens only when the user asks to sign in or create
  an account, and always shows the sign-in page, so it never lets the previous user through by itself.
  `TokenSession` refreshes the access token a minute before it runs out, one refresh at a time, and keeps
  the refresh token encrypted with DPAPI (`ProtectedTokenStore`). Adopting a sign-in revokes the
  refresh token it replaces. A revocation is given up after 5 seconds, and the token then runs out by
  itself. A refused refresh shows the sign-in overlay. There is no sign-out.
- **Account.** The account page shows the email from the server. Changing the password or the email
  opens the server's account pages in the browser.

### Local state

Local state is one file, `state.json`, holding `LocalState`. It is machine-wide: it survives switching
user, and only the friend-activity marker is kept per user. It holds:

- `Settings` (`ClientSettings`): content stores and limits, image cache size, transfer speed limits
  (download, upload and download ahead), downloading ahead on or off,
  close-to-tray, notification switches;
- the games, keyed by `GameIdentity`, with name, local settings, active profile, pinned revision and
  recorded targets;
- savegame bindings and pending publishes;
- what friend activity has been seen.

`Store<T>` reads and writes it under one lock:

- The file is **versioned and migrated**. The original is copied aside, then carried forward one version
  at a time. It is at version 8; the step from 7 reads times stored without an offset as UTC.
- A file this build can't read (newer, too old, or corrupt) is moved aside and logged, never written
  over.
- A failed write is dropped from memory too, so memory never runs ahead of disk.
- Target display names are never stored, because a stored copy goes stale.

Sync manifests are separate files, one per target, handled by `SyncManifestStore`. An unreadable or
unknown-version manifest reads as missing, which shows as `NeverSynced` drift.

### Diagnostics

Every caught failure is logged with context. Failures the user doesn't need to act on are absorbed into
the background-problem notice, not swallowed. The error modal never shows raw exception text.

## Decisions

**The UI is built from derived state.** Lists come from stores; notices are pure functions of state; the
poll moves stores. Nothing calls "refresh" by hand, which is where "doesn't update until I click something"
bugs come from.

**One poll of change counters, not watchers per page.** One cheap request a minute keeps every store
current. Pages that aren't open cost nothing.

**Disabled, not hidden.** A missing button leaves people wondering where it went. A disabled one with a
tooltip says why.

**The editor is kept alive instead of locking navigation.** A mod list edit can be long, and a lock
would trap people on the page. Keeping it alive lets them leave and come back, and quitting still warns
them. Short forms use a navigation lock instead.

**One exit path.** Every way of quitting asks the same question and stops work the same way, so nothing is
cut off halfway without warning.

**New sign-in before dropping the old.** A cancelled or failed browser sign-in leaves the current user
signed in, with nothing lost.

**The updater never restarts a running app by itself.** Restarting mid-sync or mid-save would cut off
work. The user picks the moment, or it happens at the next start. The build-mismatch overlay forces it
only when the old build can no longer talk to the server.

**Uninstalling keeps user data.** The data folder isn't the install folder, so a reinstall picks up where
it left off.

**Local state migrates, never resets.** Bindings and active profiles are local truth that can't be
rebuilt from the server. Losing them can mean losing unsaved play.

**No offline fallback.** Cached server data shown as current would let people act on a stale picture. The
offline state is honest and blocks what can't work.

**Our own colours, not Windows'.** The Fluent theme takes its accent from the Windows setting, so the
app looked different on every machine. The palette fixes every colour, the accent included.

**Shadows are drawn, not effects.** A WPF `DropShadowEffect` renders its element again offscreen on every
change inside it and turns off ClearType for its text, which a card around a scrolling mod list can't
afford. `Surface` draws the shadow as faint rings under itself instead.

**Natural sort only for names people read.** Machine data, such as IDs and hashes, sorts ordinally, so
the order is the same everywhere and never depends on culture.
