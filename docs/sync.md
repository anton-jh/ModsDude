# Sync

Sync makes a game's mod folders match its active profile, then keeps watching them. Everything here
runs on the client, in `ModsDude.Client.Core/Sync`. The rules for local file work in
[CLAUDE.md](../CLAUDE.md#correctness-and-stability) apply throughout; this page covers how they are
met.

## How it works

### Activate and apply

- **Activating** a profile records intent: the game's `ActiveProfile` in local state, written before
  any file moves.
- **Applying** does the work, once per mod target. A failed apply doesn't undo the activation. The
  folder then shows as drift until an apply succeeds.

A game follows the profile's head, unless something pinned a revision (a savegame in compatibility
mode, or following a friend who has one). Saving a profile applies it to every game here that follows
it, unless the user chose **Save only**. Deactivating clears the intent, and optionally removes every mod
it installed.

### The content store

Mod files are kept in a **content store**, one per disk, shared by every repo and game on that disk.
Game folders get hardlinks into the store where the target allows it, and copies otherwise.

- Layout: `{root}/blobs/{hash[0..2]}/{hash}`. Every lookup is by SHA-256, and every write is verified
  against the hash it is stored under.
- The store doesn't know what a file *is*. The server maps `(repo, mod, version)` to a hash, so two repos
  that disagree about a version ask for two different addresses, and neither can serve the other's
  bytes.
- Store locations and size limits are machine-wide settings (`ClientSettings`). The default limit is
  100 GB. A store on another disk than the game is allowed; it just means copies instead of links.
- A store folder is created only in an empty folder, with a marker file. The store never writes to or
  deletes from a folder holding anything of the user's.
- Last-use times are marker files under `used/`, never the blob's own timestamp. A blob linked into a
  mod folder *is* that folder's file, and touching it would disturb the manifest.
- Eviction removes the least recently used blobs, beyond the limit (`EvictionPlan`). Only blobs held
  nowhere else count towards the limit, because evicting a linked blob frees nothing. Blobs the mod
  folders it serves are running, by their manifests, and blobs reserved by downloading ahead are
  skipped (`StorePins`).
- A store can be moved to another folder (`ContentStoreMove`).
- Every blob written or deleted raises `IContentStoreChanges.Changed` with the store's root.

### Store usage

Settings → Storage holds the store settings and shows, per store, where its space goes
(`StoreUsageService`, `StoreUsageBreakdown`).

- One card assigns a store to each disk with mod folders. Then one card per store: the disks it serves,
  its folder and size limit, its usage and its actions.
- The store list is every store serving a disk as assigned on the page, plus every saved store. A disk
  pointed at a new volume gets a card at once; its usage shows once saved.
- Saving moves every store whose folder changed, writes the rest, sweeps and measures again.
- The actions act on the saved store, so they are disabled while the page has unsaved changes or a save
  is running.

- One scan per store (`ContentStore.Scan`): a walk of the blob tree, reading link counts for four
  prefix folders at once, sorted by hash afterwards. No blob is hashed; the file name is the hash.
- While the scan runs, each repo the user is in is read: its registered versions (`IModStore`), its
  whole usage listing (`ModUsageListing`) and its live and archived profiles.
- Each blob counts its bytes in one of two columns: **store's own** (link count 1: what the limit
  counts and what deleting frees) or **shared** (another name points at the same bytes, or the link
  count can't be read).
- Each blob lands in the first bucket that applies:

| Bucket | What needs it |
| --- | --- |
| Applied in mod folders | A manifest of a mod folder this store serves |
| Linked elsewhere | Shared, but no manifest accounts for the other name |
| Live profiles | The head revision of a live profile in any repo |
| Archived profiles only | Only the head revision of an archived profile |
| Older revisions only | Only older revisions, including one a savegame pins |
| In a repo, not pinned | Registered, pinned by nothing |
| Not in your repos | No repo the user is in has the hash. It may not be downloadable again |
| Unknown while offline | Offline, so the repos weren't read |

- A head profile the snapshot doesn't know counts as live.
- Every claim on a blob is listed with it, not only the winning one.
- **Duplicates** (`ModFolderDuplicates`) are mods on disk twice: a file in a mod folder the store serves,
  still as its manifest recorded it, and an unshared blob with the same hash. They come from files that
  already matched when the folder was applied: the apply keeps those instead of linking them. Only targets
  that allow hardlinks, on the store's volume, count.
- The page also shows what the next sweep would drop, temporary files and rescued files.
- A store is measured when the page opens, and again a second after a blob lands in or leaves it, a
  mod folder is applied, or profiles change.

**Free unused space** deletes the store's own blobs in the archived, older, unpinned and not-in-repos
buckets, and the temporary files. It also replaces duplicates with hardlinks to the store. It needs the
server.

1. Read the repos again.
2. Take the store's exclusive lease, waiting for applies (`ContentStoreMaintenance.FreeAsync`).
3. List the blobs again and recompute the buckets inside the lease.
4. Delete one blob at a time, reading its link count again right before; a shared one is skipped.
5. Link the duplicates, folder by folder, under the folder's lease (`ContentStore.ReplaceWithLinkAsync`):
   1. hash the file and the blob; unless both match, the file is left alone;
   2. check the game isn't running and the file hasn't changed;
   3. give the blob the file's modification time, so the manifest still describes the file;
   4. link the blob beside the file, then move the link over it.

A folder that is busy, or whose game is running, keeps its duplicates, and the toast says why.

The confirmation lists each bucket's files and bytes, and says when files can't be downloaded again.
Cancelling between files leaves a valid store and mod folder, and running it again converges. A file that
can't be deleted or linked is counted and logged. A profile saved between steps 1 and 2 can cost one
download, never data.

The page also offers **Verify store** (below) and moving the store's **rescued files** to the Recycle
Bin.

### Hardlinks

A target allows hardlinks only if `ModTarget.SupportsHardlinks` is set, which means someone has tested
that nothing rewrites mod files in place there. Turning it off makes the next apply replace every linked
file with a copy (the `Unlink` action).

Blobs stay writable. Marking them read-only would block the harmless rename-over that in-game updaters
do on Windows. Rewrites are detected instead. `StoreIntegrityService` runs before every plan and on every
drift check. It compares each mod-folder file's size and time with the manifest. For a file that changed,
it checks whether the file is still the store blob itself, and if so, hashes the blob. A rewritten blob is
marked suspect in the manifest, evicted and downloaded again. The Storage page can also verify a whole
store (`ContentStoreMaintenance.VerifyAsync`).

### Planning

`ProfileApplyService` (in the app) drives an apply through `ModSyncService`. Each apply goes through
these steps, all before touching disk:

1. Take leases on the mod folders.
2. Refuse if a held savegame forbids this apply (see [Savegames](savegames.md#holding-a-save)).
3. Recover crash leftovers in the folder (`ModFolderRecovery`): staging copies and half-done renames.
   Refuse if there are any and the game is running.
4. Check the store's integrity for that folder.
5. Build the plan (`ModSyncPlanBuilder`, `ModSyncPlanner`):
   - read the folder, using the manifest so only changed files are opened;
   - ask the adapter for the layout;
   - classify every file.
6. Refuse if the plan changes anything and the game is running (`GameRunningGuard`, from the adapter's
   `ProcessNames`). A folder that already matches is recorded in the manifest, game running or not.
7. Check free disk space per volume, keeping a 1 GB reserve (`DiskSpaceGuard`).
8. Confirm:
   - The plan is shown for confirmation when the caller asks for it and there is work to do.
   - Separately, if any file the repo can't reproduce would be removed or replaced, a modal always asks
     whether it goes to the Recycle Bin or to a folder of the user's choice.

Each file gets one action:

| Action | When |
| --- | --- |
| `Keep` | Pinned, present, bytes match |
| `Rename` | As `Keep`, but under the wrong name |
| `Unlink` | As `Keep`, but hardlinked on a target that no longer allows it |
| `Install` | Pinned and absent |
| `Replace` | Pinned, present, wrong version or wrong bytes |
| `UninstallRecoverable` | Not pinned, and its bytes are registered in this repo or in the repo the folder was last applied from |
| `Quarantine` | Not pinned and not registered anywhere: the user's own file |

Files that aren't mods are left alone, unless one sits at a name an install needs. On a shared target,
only files ModsDude installed, or that sit at a name the layout is about to use, are considered at all.

### Executing

`ModSyncExecutor` runs the plan in this order:

1. Check the game isn't running, take a shared lease on the stores, and check the disk space again.
2. **Fetch** everything the plan needs into the store (`ModFetcher`): from any store on the machine
   first, otherwise downloaded. A blob already being fetched into the same store, by another apply or
   by downloading ahead, is joined rather than fetched twice (`ContentFetchGate`). Large files download as parallel ranged requests, reassembled into one
   ordered stream so verification has a single path. Each range is pinned to the first answer's strong
   ETag; a file served without one, as some remote sources do, downloads as one request.
   A range refused because the ETag moved is asked for again unpinned, and the download carries on when
   that still has the same content hash metadata and length, since the server writes metadata whenever
   it claims a file; otherwise it fails. If a store copy fails verification, the fetcher
   tries the next store, then the download. Fetching changes nothing in the game folder, so a failure or
   cancel here leaves the game exactly as it was.
3. Check the game still isn't running.
4. **Remove**:
   - A recoverable file still matching what the plan saw never goes to the Recycle Bin. It is deleted
     if it is the serving store's blob under a second name. Otherwise it is re-hashed: deleted if the
     serving store already holds that hash, moved into the serving store if not. It must be the serving
     store; a copy in another store doesn't count.
   - Everything else goes to the folder the user chose, otherwise to the Recycle Bin. If the bin can't
     take a file (deletes immediately, too small, a `subst` drive), it goes to the store's quarantine
     folder. If that fails too, the file stays and the item fails.
5. **Install**: hardlink straight to the final name, or copy under a temporary name and then move into
   place. An existing file is never overwritten.
6. **Apply managed file edits** from the layout.
7. **Write the manifest**: atomically, once per target, only on success.

### The manifest

`SyncManifest` (format v4; v3 is upgraded on read, anything older reads as missing) records, per
target:

- what the last apply installed: mod, version, hash, file name, size, time, lock;
- the managed files;
- the files left alone;
- which repo, profile and revision it was, the folder and when;
- whether the target is shared.

It lives in the client's state folder, never in the game folder. Between applies it changes only to mark
entries whose blobs turned out to be corrupt (`ContentSuspect`). The profile is the source of truth; the
manifest is only an optimisation and the drift baseline.

### Drift

`DriftService` compares each target with its manifest and the profile's current revision (the one a
held savegame pins, or the head while online):

| Status | Meaning |
| --- | --- |
| `InSync` | Folder matches the last apply, and the profile hasn't moved |
| `Drifted` | Mods were added, removed or replaced, managed files were edited, or the profile has a newer revision |
| `NeverSynced` | An active profile but no manifest. Loud, because something is intended and nothing is recorded |
| `NotApplied` | The manifest describes another profile |
| `FolderRepointed` | The manifest describes another folder |
| `FolderUnreachable` | Unplugged drive or offline path. Unknown, not drifted |
| `NoActiveProfile` | Nothing to compare with |
| `DanglingProfile` | The profile's repo is gone or no longer reachable for this user |

The check is cheap:

- Known files are compared by size and time, and by whether they are marked suspect.
- Only files added since the last apply are opened, so that a non-mod file doesn't count as drift.
- Managed files are checked by re-running their edit and seeing whether anything would change. They are
  reported apart from mods (`EditedGameFiles`).

`DriftMonitor` runs checks at startup, on window activation, on a timer, on resume and unlock, and
when a folder watcher fires. Watcher failures are logged and trigger a check. Checks don't overlap.

Drift is shown as a notice and, when the window isn't in front, as a Windows toast for critical and
warning drift, held back while a game is being played, and again when a game starts with drift (see
[Client](client.md#running-in-the-background)). Nothing ever reverts drift automatically. The
notice offers to apply.

Every folder notice is a warning: a folder that no longer matches its profile, is behind it, is still on
the last applied profile, was repointed with nothing applied, or has never been applied. Each means the
game would be played on mods that may not be its profile's.

A drifted folder's notice lists what it differs by as label/value rows (`DriftFacts`), leaving out
empty rows: Missing, Wrong version, Added, Revision (applied → current), Game files edited. The
locked-mods notice lists each locked mod with Wrong version or Missing, up to five rows, the last
becoming a count of the rest. The game overview shows the same rows under a drifted folder.

A folder whose only difference is the profile's revision (`IsProfileMoveOnly`) is behind it, by a
`RevisionGap` (applied → needed revision; across a game's folders, the oldest applied one). It gets its
own card:

- headline "'Game' is behind 'Profile'", severity Warning;
- rows Applied and Current (revision numbers);
- primary button "Update to revision N", or "Re-apply revision N" when the needed revision is older than the
  applied one (a savegame in compatibility mode);
- Review opens the profile's history with the current revision selected and its changes compared
  with the applied revision. Offered to guests too, since the history is readable at Guest. A revision
  that has been pruned or is older than the listing can't be compared with; the page then shows the
  current revision against its default comparison.

On every other drifted card, Review leads and opens the profile's mod editor with every one of the
game's mod folders as the only sources (remote sources and the repo off) and a pinned-list filter
picked by `DriftReviewFilter`:

| Drift | Filter |
| --- | --- |
| Only mods replaced with other versions (`IsUpdatesOnly`), as an in-game update leaves it | Updates |
| Anything else | Not in sources |
| The locked-mods notice | Locked |

Where a notice's Review goes is `NoticeSubject.Review`: `NoticeReview.ModList` (a filter) or
`NoticeReview.RevisionChanges` (a revision gap).

Home's repo row follows the same split: a game whose drifted folders are all only behind offers
"Update to revision N" as its one button; any other drift offers Review into the mod editor. The sync chip
says Drifted in both cases.

### Downloading ahead

`DownloadAheadService` fills the stores with a followed profile's new head revision in the background,
so the apply that follows only links files. It writes nothing but the stores.

- **Target** (`DownloadAheadTargets`): a game following a profile at head, where a mod folder was last
  applied from an older revision of that profile.
- **Never a target:**
  - a pinned game (a savegame held in compatibility mode, or following a friend who has one);
  - a folder never applied, or applied from another profile;
  - a gone repo;
  - a head the client hasn't read.
- **Runs while** the setting is on (`ClientSettings.DownloadAhead`, default on), the server answers
  and the connection isn't metered (`INetworkCostMonitor`). A running game doesn't stop it.
- **One loop** wakes on the profile poll, game and binding changes, applies, settings, connection and
  network changes. It waits 2 seconds for the burst to end, then reconciles:
  1. compute the targets and read each revision's pins (once per revision);
  2. list what an apply would have to download (`DownloadAheadPlan`): what a serving store is missing and
     some folder it serves doesn't already hold (`DownloadAheadFilesInPlace`);
  3. drop a store whose missing bytes don't fit inside its limit after a sweep, or would leave less than
     5 GB free on the disk. That answer is kept for 15 minutes, or until what the store needs changes;
  4. reserve every blob the targets need in `StorePins`;
  5. cancel blobs no longer wanted and start new ones, two at a time.
- **A file is in a folder already** when the manifest still describes it, by size and time. Of the other
  files, such as a mod installed in the game, only those the size of a missing mod are hashed, once until
  they change. In a shared folder only files the manifest describes count. A file that can't be read is
  downloaded; a folder that can't be listed skips the target.
- **A revision that moves mid-download** keeps the blobs both revisions share. Blobs of the old revision
  stay in the store as ordinary least-recently-used entries.
- **Speed:** a blob nobody else waits for pays into the download-ahead limit as well as the download limit
  (`TransferPriority`). An apply that joins it lifts that at once.
- **Leases:** each blob holds a yieldable shared lease on the stores. Maintenance waiting for an exclusive
  lease asks it to give way; it lets go, queues behind, and starts that blob again.
- **When nothing is left downloading**, it sweeps the stores, keeping what is reserved.
- **Progress strip:** one task per revision, "Downloading ahead for 'Profile'". Cancel holds that revision
  back until the targets change; what was stored stays.
- **Failures:** a file that fails waits 1, then 5, then 15 minutes before trying again, and shows in the
  background-problem notice while it waits. A file the server doesn't have is left to the apply and not
  counted. A store that can't be used, or doesn't fit, is skipped silently and logged.
- Reservations are in memory. Offline or metered, they stay; turned off, they go. After a restart, blobs
  downloaded ahead are still the most recently used, so a sweep drops them last until the service
  reserves them again.

### Leases

`ResourceLeases` lets work claim resources, not pages. Each key is spelled once, in `ResourceKeys`:

- a mod folder (by target, not path);
- a store (by normalised path);
- a repo's mod set;
- a profile;
- a savegame and a savegame folder.

Applies, imports, saves, savegame operations and settings changes take the leases they need. A busy
folder, repo, profile or savegame is **refused, not queued**, and the UI says what holds it. Stores are
different: applies wait for a shared lease, maintenance (verify, free, move, rescued files) waits for an
exclusive one, and the sweeps skip a busy store.

Downloading ahead takes a **yieldable** shared lease (`AcquireYieldableSharedAsync`). An exclusive claim
that waits asks its holders to give way; one that only tries does not. A yieldable lease is not work at
stake, so quitting doesn't list it.

## Decisions

**Content addressing is the security boundary.** All isolation between repos comes from looking up by
hash and verifying every write. One lookup by mod ID or one unverified write would break it.

**Count space by link count, attribute it by manifest and repo.** Whether deleting a blob frees anything
is a fact of the file system, so the link count decides which column its bytes are in. The manifests and
repos only say what needs it, and when they disagree with the link count (a shared blob no manifest
names) the page says so instead of guessing.

**Duplicates are linked, not deleted from the store.** Deleting the blob would free as much, but the link
also keeps the pinned bytes when an in-game update replaces the file, and leaves no second copy to come
back.

**Free unused space recomputes inside the lease.** The page's numbers are a snapshot; the delete acts only
on a listing taken while no apply can link or fetch a blob.

**One store per disk, not per repo.** Hardlinks only work within a volume, and a mod shared by five repos
should be on disk once. Storing on another disk is the user's choice of space against time.

**Detect rewrites, don't prevent them.** Read-only blobs would break game updaters on Windows, and an ACL
approach was rejected as Windows-only and fragile on non-NTFS drives. Everything in the store can be
downloaded again, so catching a rewrite quickly costs about the same as preventing it.

**Fetch everything first.** The game folder is only touched once all bytes are local and verified. A
failed or cancelled apply then leaves the game as it was, not half-updated.

**Delete only what can be fetched again, and prove it.** Recoverability is a property of the bytes, not
the version ID. A copy in another disk's store proves nothing, because that store may evict it. So a
recoverable file is deleted only when the serving store holds it; otherwise it is moved into the store.

**The user's own files go to the Recycle Bin or a folder they choose.** ModsDude doesn't own them and
can't get them back. When the bin can't take a file, a quarantine folder does.

**The manifest is an optimisation, not the truth.** Losing it costs one re-check and a loud
`NeverSynced`, never a wrong folder. It is written only on success, so it always describes a complete
apply.

**An unreachable folder is unknown, not drifted.** Warning about mods on an unplugged drive would teach
people to ignore the warning.

**Drift is detected, never reverted.** The user may have added a mod on purpose. ModsDude says so and
offers to apply.

**Activate is intent, apply is work.** The intent survives a failed apply, so the failure shows as drift
and gets fixed, instead of being forgotten.

**Lock resources, not pages, and refuse rather than wait.** A page can be left while its work carries on.
Queuing would hide why nothing is happening; refusing names the holder. Store leases are the exception,
because store maintenance is short and invisible to the user.

**Download ahead only what a followed head needs.** A followed profile's new head is very likely the next
apply. A friend's activity, a pinned revision or the repo's full mod set would download gigabytes nobody
may use, so they are left to the apply or the check-out.

**Downloading ahead gives way to everything.** It runs in the background with nobody waiting, so it yields
its store lease to maintenance, its speed to an apply that joins it, and its place in the store to the
limit. Whatever it skips, the apply still downloads.

**Never touch a running game.** A game holding its files open can corrupt them or its own state.
Checking at plan time and again just before writing catches a game started in between. Recording that a
folder already matches touches no file of the game's, so it is allowed.
