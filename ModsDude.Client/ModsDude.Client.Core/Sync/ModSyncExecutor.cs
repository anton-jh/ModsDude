using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Concurrency;
using ModsDude.Client.Core.Disks;
using ModsDude.Client.Core.GameFiles;
using ModsDude.Client.Core.GameProcesses;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.Savegames;

namespace ModsDude.Client.Core.Sync;

/// <summary>Carries out a <see cref="ModSyncPlan"/>.</summary>
internal sealed class ModSyncExecutor(
    ModFetcher fetcher,
    IContentStoreProvider storeProvider,
    ISyncManifestStore manifestStore,
    IRecycleBin recycleBin,
    IModFolders modFolders,
    ISavegamePlayAttribution playAttribution,
    IResourceLeases leases,
    IGameFileEditor fileEditor,
    IGameRunningGuard runningGuard,
    IDiskSpaceGuard diskSpaceGuard,
    TimeProvider time,
    ILogger logger)
{
    public event Action<string>? ModFolderChanged;


    /// <remarks>
    /// <para>
    /// <b>Runs under a shared lease on every store it reads.</b> The additive half of a store is
    /// already safe beside any number of other syncs - see
    /// <see cref="IResourceLeases.AcquireSharedAsync"/> - so this claims the readers' side and
    /// conflicts with nothing except the three things that delete: the settings page's sweep, its two
    /// clears, and a verify pass. Waiting for one of those is bounded, and the alternative is a
    /// fetched blob deleted between being placed and being linked.
    /// </para>
    /// <para>
    /// <b>The folder itself is not claimed here.</b> That lease belongs to the gesture rather than to
    /// one folder's execution - it has to cover the plan, the confirmation and the work as one thing -
    /// so it is taken by <c>ProfileApplyService</c> and every route into this method comes through it.
    /// </para>
    /// </remarks>
    public async Task<ModSyncResult> ExecuteAsync(
        ModSyncPlan plan,
        IProgress<ModSyncProgress>? progress,
        CancellationToken cancellationToken)
    {
        runningGuard.EnsureNotRunning(plan.Game, plan.GameName);

        var failures = new List<ModSyncFailure>();
        var quarantined = new List<QuarantinedFile>();
        var completed = false;
        var folderTouched = false;

        // Scoped tightly, because the sweep below wants the other side of this very lease.
        using (await leases.AcquireSharedAsync(
            plan.AllStores.Select(ResourceKeys.Store),
            $"Applying to {plan.ModFolder}",
            cancellationToken))
        {
            // Against the space left now rather than when the plan was confirmed, and before the
            // fetch: a full disk found part way through costs the downloads before it.
            diskSpaceGuard.EnsureRoomFor(ModSyncSpaceNeeds.For([plan]));

            failures.AddRange(await fetcher.FetchAsync(
                plan.RepoId,
                plan.ServingStore,
                plan.AllStores,
                plan.Items
                    .Where(x => x.Action is ModSyncAction.Install or ModSyncAction.Replace)
                    .Select(x => new ModFetch(
                        x.ModId,
                        x.DesiredVersion ?? throw new InvalidOperationException("An install has no version to fetch."),
                        x.DesiredHash ?? throw new InvalidOperationException("An install has no content to fetch."),
                        x.DisplayName)),
                progress,
                cancellationToken));

            if (failures.Count > 0)
            {
                // Nothing in the mod folder has been touched, so stopping here leaves the game
                // exactly as it was rather than half-applied.
                return new ModSyncResult(false, failures);
            }

            // Again, because the fetch can take minutes and the game may have started meanwhile.
            runningGuard.EnsureNotRunning(plan.Game, plan.GameName);

            // From here the folder is being changed, so whatever happens next, what anybody has cached
            // about it is out of date. Announced once the lease is let go of, below.
            folderTouched = plan.HasWork;

            try
            {
                var stillInPlace = await RemoveAsync(plan, progress, failures, quarantined, cancellationToken);
                await InstallAsync(plan, stillInPlace, progress, failures, cancellationToken);
                await ApplyManagedFilesAsync(plan, failures, cancellationToken);
            }
            catch
            {
                AnnounceChange(plan);

                throw;
            }

            completed = failures.Count == 0;

            progress?.Report(new ModSyncProgress(ModSyncPhase.Finishing, 0, 1));

            if (completed)
            {
                await WriteManifestAsync(plan);
            }
        }

        if (folderTouched)
        {
            AnnounceChange(plan);
        }

        var eviction = await Task.Run(() => Evict(plan, cancellationToken), CancellationToken.None);

        return new ModSyncResult(completed, failures)
        {
            Quarantined = quarantined,
            Eviction = eviction,
            ManifestWritten = completed
        };
    }


    private void AnnounceChange(ModSyncPlan plan)
    {
        try
        {
            ModFolderChanged?.Invoke(plan.ModFolder);
        }
        catch (Exception exception)
        {
            // A listener that throws is the listener's bug, and it must not turn an apply that worked into one
            // that is reported as failing.
            logger.LogError(exception, "A handler of ModFolderChanged failed for {Folder}.", plan.ModFolder);
        }
    }

    /// <summary>
    /// The destructive phase, under the uninstall rules: a file whose bytes the repo can reproduce is
    /// deleted where the serving store is proven to hold them and moved into that store otherwise; anything
    /// else goes to the folder the user chose or the Recycle Bin.
    /// </summary>
    /// <returns>The mods whose old file could not be moved out of the way, which are then not installed.</returns>
    private async Task<IReadOnlySet<ModKey>> RemoveAsync(
        ModSyncPlan plan,
        IProgress<ModSyncProgress>? progress,
        List<ModSyncFailure> failures,
        List<QuarantinedFile> quarantined,
        CancellationToken cancellationToken)
    {
        var removals = plan.Items
            .Where(x => x.InstalledPath is not null)
            .Where(x => x.Action is ModSyncAction.Replace or ModSyncAction.UninstallRecoverable or ModSyncAction.Quarantine)
            .ToList();

        var runStartedAt = time.GetUtcNow();
        var stillInPlace = new HashSet<ModKey>();
        var completed = 0;

        foreach (var item in removals)
        {
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(new ModSyncProgress(ModSyncPhase.Removing, completed, removals.Count)
            {
                ModId = item.ModId.Value,
                Detail = item.DisplayName
            });

            try
            {
                if (await Task.Run(() => RemoveOneAsync(plan, item, runStartedAt, cancellationToken), cancellationToken) is QuarantinedFile file)
                {
                    quarantined.Add(file);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                RecordFailure(failures, item, exception);
                stillInPlace.Add(item.ModId);
            }

            completed++;
        }

        progress?.Report(new ModSyncProgress(ModSyncPhase.Removing, completed, removals.Count));

        return stillInPlace;
    }

    /// <summary>
    /// Whether the file is still the one the plan hashed. Anything written since is treated as
    /// unrecognised and moved aside rather than deleted.
    /// </summary>
    private static bool IsAsPlanned(ModSyncItem item)
    {
        var info = new FileInfo(item.InstalledPath!);

        return info.Exists
            && info.Length == item.InstalledSize
            && info.LastWriteTimeUtc == item.InstalledModifiedUtc;
    }

    private void RecordFailure(List<ModSyncFailure> failures, ModSyncItem item, Exception exception)
    {
        logger.LogError(exception, "{Action} failed for {Mod} during sync.", item.Action, item.ModId.Value);

        lock (failures)
        {
            failures.Add(new ModSyncFailure(item.DisplayName, exception));
        }
    }

    /// <summary>
    /// Takes one file out of the mod folder. A recoverable file still as planned is deleted where it is
    /// the serving store's blob under a second name. Otherwise it is re-hashed: deleted where the serving
    /// store already holds that hash, moved into the store where it does not. Everything else, and a
    /// file that no longer hashes as planned, is quarantined.
    /// </summary>
    /// <remarks>
    /// A copy in another disk's store proves nothing here: that store's eviction is out of this
    /// apply's hands. The serving store's copy is pinned for this apply's own sweep; after that the
    /// repo, which registers the bytes, is what makes them recoverable.
    /// </remarks>
    /// <returns>Where the file went, or null where it was deleted or moved into the store.</returns>
    private async Task<QuarantinedFile?> RemoveOneAsync(
        ModSyncPlan plan,
        ModSyncItem item,
        DateTimeOffset runStartedAt,
        CancellationToken cancellationToken)
    {
        var path = item.InstalledPath!;

        if (item.InstalledIsRecoverable && item.InstalledHash is string hash && IsAsPlanned(item))
        {
            if (IsServingBlob(plan.ServingStore, path, hash))
            {
                File.Delete(path);

                return null;
            }

            try
            {
                await plan.ServingStore.IngestFileAsync(path, hash, cancellationToken);

                return null;
            }
            catch (ContentVerificationException exception)
            {
                logger.LogWarning(exception, "{File} no longer holds what the plan hashed, so it is quarantined instead.", path);
            }
        }

        return await QuarantineAsync(plan, item, runStartedAt, cancellationToken);
    }

    private static bool IsServingBlob(ContentStore store, string path, string hash)
        => FileLinks.TryGetFileIdentity(path) is FileIdentity installed
            && installed == FileLinks.TryGetFileIdentity(store.GetBlobPath(hash));

    private async Task<QuarantinedFile> QuarantineAsync(ModSyncPlan plan, ModSyncItem item, DateTimeOffset runStartedAt, CancellationToken cancellationToken)
    {
        var path = item.InstalledPath!;

        // The user's own choice comes first, where they made one. A folder that then cannot be written
        // to - a drive that went away between the dialog and the work - falls through to the bin rather
        // than leaving the file where it blocks the install: they asked for the file to be kept, and
        // the bin keeps it.
        if (plan.QuarantineFolder is string chosen && await TryMoveIntoAsync(chosen, path, cancellationToken) is string moved)
        {
            return new QuarantinedFile(item.ModId, path, QuarantineDestination.ChosenFolder) { Path = moved };
        }

        if (recycleBin.TryRecycle(path))
        {
            return new QuarantinedFile(item.ModId, path, QuarantineDestination.RecycleBin);
        }

        // A drive with the Recycle Bin turned off, or a network path. The file moves into the store's
        // quarantine folder, and where that fails too it stays in the mod folder and the item fails.
        try
        {
            return new QuarantinedFile(item.ModId, path, QuarantineDestination.QuarantineFolder)
            {
                Path = await MoveIntoAsync(plan.ServingStore.GetQuarantineDirectory(runStartedAt), path, cancellationToken)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new IOException($"'{Path.GetFileName(path)}' could not be moved out of the mod folder, so it was left where it is.", exception);
        }
    }

    /// <returns>Where the file went, or null where it is still in the mod folder.</returns>
    private async Task<string?> TryMoveIntoAsync(string folder, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await MoveIntoAsync(folder, path, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not move {File} into the chosen folder {Folder}.", path, folder);

            return null;
        }
    }

    /// <summary>Moves a file into a folder under a name nothing there already has.</summary>
    private async Task<string> MoveIntoAsync(string folder, string path, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);

        var destination = FileSystemHelper.GetUnusedPath(folder, Path.GetFileName(path));

        await FileSystemHelper.MoveFileAsync(path, destination, logger, cancellationToken);

        return destination;
    }

    /// <param name="stillInPlace">
    /// Mods whose old file, or a file blocking the new one, could not be moved aside. Installing them
    /// would put a second file beside the first, or fail on it.
    /// </param>
    private async Task InstallAsync(
        ModSyncPlan plan,
        IReadOnlySet<ModKey> stillInPlace,
        IProgress<ModSyncProgress>? progress,
        List<ModSyncFailure> failures,
        CancellationToken cancellationToken)
    {
        // Renames and unlinks ride along: they are the same question - "make the folder hold this
        // file under this name" - answered from the file already there instead of from the store.
        var installs = plan.Items
            .Where(x => x.Action is ModSyncAction.Install or ModSyncAction.Replace or ModSyncAction.Rename or ModSyncAction.Unlink)
            .Where(x => stillInPlace.Contains(x.ModId) is false)
            .ToList();

        var completed = 0;

        foreach (var item in installs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(new ModSyncProgress(ModSyncPhase.Installing, completed, installs.Count)
            {
                ModId = item.ModId.Value,
                Detail = item.DisplayName
            });

            try
            {
                await Task.Run(() => Materialize(plan, item), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                RecordFailure(failures, item, exception);
            }

            completed++;
        }

        progress?.Report(new ModSyncProgress(ModSyncPhase.Installing, completed, installs.Count));
    }

    /// <summary>
    /// Brings every managed file in line with the mods now in the folder. Each edit is recomputed
    /// from the file as it is now, so one the game rewrote since the plan keeps its changes.
    /// </summary>
    private async Task ApplyManagedFilesAsync(ModSyncPlan plan, List<ModSyncFailure> failures, CancellationToken cancellationToken)
    {
        foreach (var managed in plan.ManagedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await Task.Run(() => fileEditor.Apply(plan.ModFolder, managed.Edit), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Could not update {File} during sync.", managed.FullPath);

                failures.Add(new ModSyncFailure(managed.Edit.RelativePath, exception));
            }
        }
    }

    /// <summary>
    /// Makes the mod folder hold this item's file, under the name the adapter says it belongs under
    /// - a second directory entry into the store where that is safe, a copy otherwise, for a rename
    /// just the name, since the right bytes are already there, and for an unlink the name and then a
    /// copy of those bytes over the link.
    /// </summary>
    /// <remarks>
    /// Never replaces another file. The removal phase is the only thing that takes files out of a mod
    /// folder, so a file at the destination is one the plan did not know about, and the install fails
    /// instead.
    /// </remarks>
    private void Materialize(ModSyncPlan plan, ModSyncItem item)
    {
        var destination = Path.Combine(plan.ModFolder, item.FileName!);

        if (item.Action is ModSyncAction.Rename)
        {
            Rename(item.InstalledPath!, destination);

            return;
        }

        if (item.Action is ModSyncAction.Unlink)
        {
            Rename(item.InstalledPath!, destination);
            ReplaceWithCopy(destination);

            return;
        }

        var hash = item.DesiredHash!;
        var blob = plan.ServingStore.GetBlobPath(hash);

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        if (File.Exists(destination))
        {
            throw new IOException($"'{Path.GetFileName(destination)}' appeared in the mod folder after the plan was made, so it was left alone.");
        }

        if (plan.Materialization.Method is MaterializationMethod.Hardlink &&
            FileLinks.TryCreateHardLink(destination, blob))
        {
            return;
        }

        // A copied file inherits the blob's read-only-ness and timestamps on some paths; make sure
        // the game sees an ordinary, writable file of its own.
        CopyIntoPlace(blob, destination, overwrite: false, staged =>
        {
            staged.IsReadOnly = false;
            staged.LastWriteTimeUtc = time.GetUtcNow().UtcDateTime;
        });
    }

    /// <summary>
    /// Gives a hardlinked file data of its own, so nothing written to it afterwards reaches the store.
    /// The link being replaced is the store blob's other name, so no bytes are lost with it.
    /// </summary>
    private void ReplaceWithCopy(string path)
    {
        var modified = File.GetLastWriteTimeUtc(path);

        CopyIntoPlace(path, path, overwrite: true, staged => staged.LastWriteTimeUtc = modified);
    }

    /// <summary>
    /// Copied beside the destination and renamed onto it, so the name only ever holds a complete file:
    /// a disk filling up or a kill part way leaves the staging file, never a short mod.
    /// </summary>
    private void CopyIntoPlace(string source, string destination, bool overwrite, Action<FileInfo>? prepare = null)
    {
        var staging = Path.Combine(Path.GetDirectoryName(destination)!, $"{Guid.NewGuid():N}{FileSystemHelper.StagingExtension}");

        try
        {
            File.Copy(source, staging);
            prepare?.Invoke(new FileInfo(staging));
            File.Move(staging, destination, overwrite);
        }
        catch
        {
            FileSystemHelper.TryDeleteFile(staging, logger);

            throw;
        }
    }

    /// <summary>
    /// Gives an already-correct file the name the repo registered for it.
    /// </summary>
    /// <remarks>
    /// A directory operation, so it costs nothing and keeps every hardlink into the blob intact. The
    /// fallback is for the case that motivates the whole action: a rename that only changes case is,
    /// to a case-insensitive filesystem, a move onto a path that already exists, and not every one of
    /// them allows it. Going through a name nothing holds is the same rename in two steps, and the
    /// file is put back under its old name if the second step fails.
    /// </remarks>
    private void Rename(string from, string to)
    {
        if (string.Equals(from, to, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            File.Move(from, to);
        }
        catch (IOException) when (File.Exists(from))
        {
            var staging = ModFolderRecovery.GetRenamingPath(to);

            File.Move(from, staging);

            try
            {
                File.Move(staging, to);
            }
            catch (Exception exception)
            {
                try
                {
                    File.Move(staging, from);
                }
                catch (Exception moveBack)
                {
                    // Left under the staging name, which the next plan puts back under its wanted name.
                    logger.LogError(moveBack, "Could not move {Staging} back to {File} after a failed rename.", staging, from);

                    throw new AggregateException($"'{Path.GetFileName(from)}' could not be renamed, and was left as '{Path.GetFileName(staging)}'.", exception, moveBack);
                }

                throw;
            }
        }
    }

    /// <summary>
    /// Records what is now installed, so the next drift check is a directory listing rather than
    /// 2,000 archives opened - and, first, closes the revision the folder is leaving.
    /// </summary>
    /// <remarks>
    /// <b>The observation goes here rather than at the callers because this is where the revision
    /// moves.</b> The manifest is the only thing that says which mod list this folder runs, so once
    /// it has been rewritten an evening played before the apply is indistinguishable from one played
    /// after, and the savegame's next check-in would name a list it never ran on. Folding the two
    /// together means no path can rewrite the manifest without attributing the play first - the same
    /// by-construction argument the binding store's one-per-slot rule rests on. Nothing is skipped for
    /// a plan that changed no files: a revision can move without a single mod doing so, and the
    /// no-work path rewrites the manifest too.
    /// </remarks>
    public async Task WriteManifestAsync(ModSyncPlan plan)
    {
        // This target's own holds, because this target's manifest is what is about to move: a save in
        // the MP client's savegame folder was played against the MP client's mods, and the dedicated
        // server's apply has nothing to say about it.
        //
        // Deliberately not the caller's token. By this point the folder is already what the profile
        // asked for and the manifest is about to say so; abandoning the attribution here would credit
        // everything played on the outgoing revision to the incoming one, quietly and permanently.
        await playAttribution.ObserveAsync(plan.TargetRef, CancellationToken.None);

        await Task.Run(() => manifestStore.Write(BuildManifest(plan)), CancellationToken.None);
    }

    private SyncManifest BuildManifest(ModSyncPlan plan)
    {
        var entries = new List<SyncManifestEntry>();

        foreach (var item in plan.Items.Where(x => x.Action is ModSyncAction.Keep or ModSyncAction.Rename or ModSyncAction.Unlink or ModSyncAction.Install or ModSyncAction.Replace))
        {
            var path = item.Action is ModSyncAction.Keep
                ? item.InstalledPath!
                : Path.Combine(plan.ModFolder, item.FileName!);

            var info = new FileInfo(path);

            if (info.Exists is false)
            {
                continue;
            }

            entries.Add(new SyncManifestEntry(
                item.ModId.Value,
                item.DesiredVersion!.Value.Value,
                item.DesiredHash!,
                info.Name,
                info.Length,
                info.LastWriteTimeUtc)
            {
                Locked = item.Locked,
                DisplayName = item.DisplayName,
                ContentSuspect = ChangedSincePlanned(item, info)
            });
        }

        return new SyncManifest
        {
            Target = plan.TargetRef,
            RepoId = plan.RepoId,
            ProfileId = plan.ProfileId,
            ProfileName = plan.ProfileName,
            ProfileRevision = plan.ProfileRevision,
            SyncedAt = time.GetUtcNow(),
            ModFolder = plan.ModFolder,
            Entries = entries,
            // Only the ones still there: a file that was blocking an install has just been
            // quarantined, and recording it would describe a folder that no longer exists.
            UnmanagedFiles = [.. plan.UnmanagedFiles.Where(x => File.Exists(Path.Combine(plan.ModFolder, x.FileName)))],
            ManagedFiles = [.. plan.ManagedFiles.Select(x => Path.GetRelativePath(plan.ModFolder, x.FullPath))],
            Shared = plan.Target.Shared
        };
    }

    /// <summary>
    /// Whether a file the plan kept has been written to since it was hashed. Its bytes are then
    /// unknown, and the entry says so rather than vouching for the plan's hash.
    /// </summary>
    private static bool ChangedSincePlanned(ModSyncItem item, FileInfo info)
        => item.Action is ModSyncAction.Keep or ModSyncAction.Rename or ModSyncAction.Unlink
            && (info.Length != item.InstalledSize || info.LastWriteTimeUtc != item.InstalledModifiedUtc);

    /// <summary>
    /// Trims the serving store back inside its size limit, never dropping what an active profile on
    /// a disk it serves is relying on.
    /// </summary>
    /// <remarks>
    /// <b>Skipped rather than queued when the store is busy.</b> This is the one exclusive claim in
    /// the app that refuses to wait: it runs at the end of every apply, on a store other applies are
    /// very likely reading, and waiting for them would serialise every sync on the disk - a real cost
    /// to avoid a race that costs one re-download. Everything in a store is registered in a repo and
    /// re-downloadable, so the sweep skipped here is simply the next apply's sweep.
    /// </remarks>
    private ContentStoreEvictionResult? Evict(ModSyncPlan plan, CancellationToken cancellationToken)
    {
        try
        {
            using var lease = leases.TryAcquireExclusive(
                ResourceKeys.Store(plan.ServingStore), $"Tidying the store on {plan.ServingStore.VolumeRoot}");

            if (lease is null)
            {
                logger.LogDebug(
                    "Skipped the post-sync sweep: the store on {Volume} is busy.", plan.ServingStore.VolumeRoot);

                return null;
            }

            plan.ServingStore.DeleteTemporaryFiles();

            return plan.ServingStore.Evict(GetPinnedHashes(plan), CancellationToken.None);
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested is false)
        {
            // Housekeeping. A store that could not be swept is a store that is too big, not a failed
            // sync - and the mod folder is already correct by this point.
            logger.LogWarning(exception, "Could not evict from the content store after syncing.");

            return null;
        }
    }

    /// <summary>
    /// Everything an active profile needs on a disk this store serves: this sync's own set, plus what
    /// every other folder's manifest says it is running.
    /// </summary>
    /// <remarks>
    /// <b>The skip is this target, not this game.</b> A game's other targets are other folders
    /// running their own installed sets, and skipping the whole game would evict what the dedicated
    /// server is holding the moment the MP client is synced - a re-download on the next apply of a
    /// folder nobody touched. Only the folder being synced right now is covered by the plan's own
    /// hashes above.
    /// </remarks>
    private IReadOnlySet<string> GetPinnedHashes(ModSyncPlan plan)
    {
        var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // What this apply removed too, so a file deleted because the store holds its bytes is not
        // then evicted by the same apply.
        foreach (var hash in plan.Items.SelectMany(x => new[] { x.DesiredHash, x.InstalledHash }).OfType<string>())
        {
            pinned.Add(hash);
        }

        foreach (var folder in modFolders.GetAll())
        {
            if (folder.Target == plan.TargetRef)
            {
                continue;
            }

            if (FileSystemHelper.ArePathsEqual(storeProvider.GetStoreServing(folder.ModFolder).RootPath, plan.ServingStore.RootPath) is false)
            {
                continue;
            }

            foreach (var entry in manifestStore.TryRead(folder.Target)?.Entries ?? [])
            {
                pinned.Add(entry.ContentHash);
            }
        }

        return pinned;
    }
}
