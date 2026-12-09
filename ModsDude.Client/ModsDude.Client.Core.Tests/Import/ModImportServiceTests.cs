using Microsoft.Extensions.Logging.Abstractions;
using ModsDude.Client.Core.GameAdapters;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Import;
using ModsDude.Client.Core.ModVersions;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.Mods;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Core.Tests.Models;
using ModsDude.Client.Core.Tests.RemoteSources;
using ModsDude.Client.Core.Tests.Stores;
using ModsDude.Client.Core.Tests.Sync;
using System.Text;
using static ModsDude.Client.Core.Tests.Keys;

namespace ModsDude.Client.Core.Tests.Import;

public class ModImportServiceTests : IDisposable
{
    private static readonly ModSource _downloads =
        new(ModSourceId.Downloads, "Downloads", @"C:\Downloads", ModSourceKind.Downloads);

    private static readonly ModSource _game =
        new(ModSourceId.ForTarget(Keys.Target()), "FS25", @"C:\FS25\mods", ModSourceKind.Game);

    private readonly FakeModsDudeServer _server = new();
    private readonly RecordingModImagePublisher _imagery = new();
    private readonly FakeModFileUploader _uploader;
    private readonly FakeRecycleBin _recycleBin = new();
    private readonly TempDirectory _temp = new("import");
    private readonly ContentStore _store;
    private readonly ModImportService _service;


    public ModImportServiceTests()
    {
        _uploader = new FakeModFileUploader(_server);
        _store = new ContentStore(@"C:\", _temp.CreateSubdirectory("store"), long.MaxValue);
        _service = new ModImportService(
            _server,
            _server,
            new ModStore(_server, InlineStoreDispatcher.Instance, NullLogger<ModStore>.Instance),
            _uploader,
            _imagery,
            _recycleBin,
            new FakeStoreProvider(_store),
            new FakeRemoteModDownloader(_temp),
            new InMemoryRemoteDownloadNotes(),
            NullLogger<ModImportService>.Instance);
    }


    public void Dispose()
    {
        _temp.Dispose();
        GC.SuppressFinalize(this);
    }


    [Fact]
    public async Task A_renewed_link_names_the_same_upload_and_the_registration_names_it_too()
    {
        _uploader.RenewEveryLink = true;

        var result = await ImportAsync([Local("FS25_Plough", "1.0")]);

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);

        var (first, renewal) = (_server.LinkedUploads[0], _server.LinkedUploads[1]);
        Assert.Null(first);
        Assert.NotNull(renewal);
        Assert.Equal(renewal, Assert.Single(_server.Registrations).Value.UploadId);
    }

    [Fact]
    public async Task A_stored_file_adopted_after_a_failed_registration_is_registered_without_an_upload()
    {
        var version = Local("FS25_Plough", "1.0");
        _server.PlaceOrphan(version.Identity, await HashOf(version));

        var result = await ImportAsync([version]);

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);
        Assert.Null(Assert.Single(_server.Registrations).Value.UploadId);
    }

    [Fact]
    public async Task A_mod_is_linked_uploaded_and_only_then_registered()
    {
        var result = await ImportAsync([Local("FS25_Plough", "1.0")]);

        Assert.Equal(
            [ServerCallKind.Link, ServerCallKind.Upload, ServerCallKind.Register],
            _server.Journal.Where(x => x.Kind is not ServerCallKind.GetMods).Select(x => x.Kind));

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);
    }

    [Fact]
    public async Task The_upload_link_is_asked_for_with_the_size_of_the_file()
    {
        await ImportAsync([Local("FS25_Plough", "1.0")]);

        var expected = Encoding.UTF8.GetByteCount("mod bytes of FS25_Plough 1.0");

        Assert.Equal(expected, _server.LinkedSize(new ModVersionIdentity(Mod("FS25_Plough"), V("1.0"))));
    }

    [Fact]
    public async Task The_file_is_in_storage_before_every_registration_even_with_many_mods_at_once()
    {
        var versions = Enumerable.Range(0, 12).Select(x => Local($"FS25_Mod{x}", "1.0")).ToList();

        var result = await ImportAsync(versions);

        Assert.All(result.Items, x => Assert.Equal(ModImportStatus.Registered, x.Status));

        // Concurrency across mods is what must not weaken the invariant, so it is asserted per mod
        // rather than over the journal as a whole.
        foreach (var version in versions)
        {
            var journal = _server.Journal;

            var upload = journal.ToList().FindIndex(x => x.Kind is ServerCallKind.Upload && x.Identity == version.Identity);
            var register = journal.ToList().FindIndex(x => x.Kind is ServerCallKind.Register && x.Identity == version.Identity);

            Assert.True(upload >= 0, $"{version.ModId} was registered without ever being uploaded");
            Assert.True(upload < register, $"{version.ModId} was registered before its file was stored");
        }
    }

    [Fact]
    public async Task Several_mods_import_at_once_but_never_more_than_asked_for()
    {
        var versions = Enumerable.Range(0, 12).Select(x => Local($"FS25_Mod{x}", "1.0")).ToList();

        await ImportAsync(versions, x => x with { MaxConcurrentMods = 3 });

        Assert.True(_uploader.PeakConcurrency > 1, "nothing ran concurrently, so the bound proves nothing");
        Assert.True(_uploader.PeakConcurrency <= 3, $"{_uploader.PeakConcurrency} mods were in flight at once");
    }


    [Fact]
    public async Task Versions_of_one_mod_register_one_at_a_time_and_oldest_first()
    {
        var versions = new[]
        {
            Local("FS25_Plough", "1.2"),
            Local("FS25_Plough", "1.0"),
            Local("FS25_Plough", "1.1")
        };

        await ImportAsync(versions);

        Assert.Equal(Vs("1.0", "1.1", "1.2"), _server.CallsOf(ServerCallKind.Register).Select(x => x.VersionId));
        Assert.Equal(Vs("1.0", "1.1", "1.2"), _server.VersionsOf(Mod("FS25_Plough")));
    }

    /// <summary>
    /// v1 and v4 registered, v2 in a game's mod folder and v3 in Downloads. Each insert names the version it goes before, and v4's position moves.
    /// </summary>
    [Fact]
    public async Task Two_new_versions_of_one_mod_are_placed_against_the_final_intended_order()
    {
        _server.Seed(Mod("FS25_Plough"), "1.0", "4.0");

        await ImportAsync(
        [
            Local("FS25_Plough", "2.0", source: _game),
            Local("FS25_Plough", "3.0", source: _downloads)
        ]);

        Assert.Equal(Vs("2.0", "3.0"), _server.CallsOf(ServerCallKind.Register).Select(x => x.VersionId));
        Assert.Equal(Vs("1.0", "2.0", "3.0", "4.0"), _server.VersionsOf(Mod("FS25_Plough")));
    }


    [Fact]
    public async Task A_version_the_repo_already_has_is_a_success_that_uploads_nothing()
    {
        _server.Seed(Mod("FS25_Plough"), "1.0");

        var result = await ImportAsync([Local("FS25_Plough", "1.0")]);

        Assert.Equal(ModImportStatus.AlreadyRegistered, Assert.Single(result.Items).Status);
        Assert.Empty(_server.CallsOf(ServerCallKind.Upload));
        Assert.Empty(_server.CallsOf(ServerCallKind.Register));
    }

    [Fact]
    public async Task An_orphaned_file_matching_ours_is_adopted_without_uploading_it_again()
    {
        var version = Local("FS25_Plough", "1.0");

        // What a run that uploaded and then died leaves behind: no upload link can be minted for
        // this address again, so the only way to finish it is to register against what is there.
        _server.PlaceOrphan(version.Identity, await HashOf(version));

        var result = await ImportAsync([version]);

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);
        Assert.Empty(_server.CallsOf(ServerCallKind.Upload));
        Assert.Equal(Vs("1.0"), _server.VersionsOf(Mod("FS25_Plough")));
    }

    [Fact]
    public async Task An_orphaned_file_that_is_not_ours_is_reported_and_nothing_is_registered()
    {
        var version = Local("FS25_Plough", "1.0", content: "our build");

        _server.PlaceOrphan(version.Identity, await HashOf(Local("FS25_Plough", "1.0", content: "somebody else's build")));

        var result = await ImportAsync([version]);

        // Registering here would record a hash describing bytes nobody can download, and the blob
        // exists so no upload link could ever be minted to repair it.
        Assert.Equal(ModImportStatus.ContentMismatch, Assert.Single(result.Items).Status);
        Assert.Empty(_server.CallsOf(ServerCallKind.Register));
        Assert.Empty(_server.VersionsOf(Mod("FS25_Plough")));
    }

    [Fact]
    public async Task A_deleted_versions_file_the_server_cannot_delete_yet_fails_the_version()
    {
        var version = Local("FS25_Plough", "1.0");

        _server.PlaceFileAwaitingDeletion(version.Identity);

        var result = await ImportAsync([version]);

        var item = Assert.Single(result.Items);
        Assert.Equal(ModImportStatus.Failed, item.Status);
        Assert.NotNull(item.Message);
        Assert.Empty(_server.CallsOf(ServerCallKind.Upload));
        Assert.Empty(_server.CallsOf(ServerCallKind.Register));
    }

    [Fact]
    public async Task A_stored_file_whose_contents_nobody_recorded_is_not_registered_against()
    {
        var version = Local("FS25_Plough", "1.0");

        _server.PlaceOrphan(version.Identity, null);

        var result = await ImportAsync([version]);

        Assert.Equal(ModImportStatus.ContentMismatch, Assert.Single(result.Items).Status);
        Assert.Empty(_server.CallsOf(ServerCallKind.Register));
    }

    [Fact]
    public async Task A_concurrent_upload_of_the_same_file_is_adopted_when_it_committed_first()
    {
        var version = Local("FS25_Plough", "1.0");
        var hash = await HashOf(version);

        // A teammate's import of the same file commits while this one is still uploading.
        _uploader.OnUpload = _ =>
        {
            _server.PlaceOrphan(version.Identity, hash);
            return Task.CompletedTask;
        };

        var result = await ImportAsync([version]);

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);
        Assert.Equal(Vs("1.0"), _server.VersionsOf(Mod("FS25_Plough")));
    }

    [Fact]
    public async Task A_different_build_stored_for_the_version_while_ours_uploaded_is_reported()
    {
        var version = Local("FS25_Plough", "1.0", content: "our build");
        var theirs = await HashOf(Local("FS25_Plough", "1.0", content: "somebody else's build"));

        _uploader.OnUpload = _ =>
        {
            _server.PlaceOrphan(version.Identity, theirs);
            return Task.CompletedTask;
        };

        var result = await ImportAsync([version]);

        // Their bytes are what is stored, and copying ours into place never replaces them, so nothing
        // that describes ours may be registered.
        Assert.Equal(ModImportStatus.ContentMismatch, Assert.Single(result.Items).Status);
        Assert.Empty(_server.VersionsOf(Mod("FS25_Plough")));
        Assert.Equal(theirs, _server.RecordedHash(version.Identity));
    }

    [Fact]
    public async Task A_mod_imported_from_a_secondary_source_lands_in_the_store_that_will_serve_it()
    {
        var version = Local("FS25_Plough", "1.0", source: _downloads);

        var result = await ImportAsync([version]);

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);

        // Without this the first sync downloads back bytes that were on the machine the whole time.
        Assert.True(_store.Contains(await HashOf(version)), "the imported file never reached the store");
    }

    [Fact]
    public async Task A_mod_imported_out_of_the_mod_folder_is_not_copied_into_the_store()
    {
        var version = Local("FS25_Plough", "1.0", source: _game);

        await ImportAsync([version]);

        // Sync keeps that file where it is, so a store copy would duplicate the archive for nothing
        // - and across a 2,000-mod install, tens of gigabytes of nothing.
        Assert.False(_store.Contains(await HashOf(version)), "the mod folder's own file was duplicated into the store");
    }

    [Fact]
    public async Task Seeding_the_store_is_skipped_where_no_mod_folder_on_this_machine_wants_it()
    {
        var version = Local("FS25_Plough", "1.0", source: _downloads);

        // A repo whose game is not installed here. There is no store that would ever serve these
        // bytes, so writing one would only be a folder nothing reads.
        var result = await ImportAsync([version], x => x with { ModFolders = [] });

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);
        Assert.False(_store.Contains(await HashOf(version)));
    }

    [Fact]
    public async Task Importing_the_same_selection_twice_does_nothing_the_second_time()
    {
        // The same rows, because a catalog snapshot taken before the first run still says these
        // versions are local-only.
        var versions = new[] { Local("FS25_Plough", "1.0"), Local("FS25_Trailer", "2.1") };

        await ImportAsync(versions);

        var registrations = _server.CallsOf(ServerCallKind.Register).Count;

        var second = await ImportAsync(versions);

        Assert.All(second.Items, x => Assert.Equal(ModImportStatus.AlreadyRegistered, x.Status));
        Assert.Equal(registrations, _server.CallsOf(ServerCallKind.Register).Count);
        Assert.Equal(2, _server.CallsOf(ServerCallKind.Upload).Count);
    }


    [Fact]
    public async Task A_placement_that_lost_its_race_is_recomputed_against_the_new_order_and_retried()
    {
        _server.Seed(Mod("FS25_Plough"), "1.0", "4.0");

        var landed = false;

        _server.BeforeRegister = identity =>
        {
            if (landed is false && identity.VersionId == V("2.0"))
            {
                // Somebody else inserts between the two neighbours this import named, so 1.0 and
                // 4.0 are no longer adjacent and the placement is refused.
                landed = true;
                _server.RegisterElsewhere(new ModVersionIdentity(Mod("FS25_Plough"), V("3.0")), V("1.0"), V("4.0"));
            }

            return Task.CompletedTask;
        };

        var result = await ImportAsync([Local("FS25_Plough", "2.0")]);

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);
        Assert.Equal(Vs("1.0", "2.0", "3.0", "4.0"), _server.VersionsOf(Mod("FS25_Plough")));

        // Refetched rather than retried blind: the second attempt asserts different neighbours.
        Assert.Equal(2, _server.CallsOf(ServerCallKind.Register).Count);
        Assert.True(_server.Journal.Count(x => x.Kind is ServerCallKind.GetMods) >= 2);
    }

    [Fact]
    public async Task A_placement_that_keeps_losing_is_reported_rather_than_retried_forever()
    {
        _server.Seed(Mod("FS25_Plough"), "1.0", "4.0");

        var inserted = 0;

        _server.BeforeRegister = identity =>
        {
            if (identity.VersionId == V("2.0"))
            {
                // Always straight after 1.0, so every recomputed placement loses its race too.
                inserted++;
                _server.RegisterElsewhere(
                    new ModVersionIdentity(Mod("FS25_Plough"), V($"3.{inserted}")),
                    V("1.0"),
                    _server.VersionsOf(Mod("FS25_Plough"))[1]);
            }

            return Task.CompletedTask;
        };

        var result = await ImportAsync([Local("FS25_Plough", "2.0")], x => x with { MaxPlacementRetries = 2 });

        Assert.Equal(ModImportStatus.Failed, Assert.Single(result.Items).Status);
        Assert.Equal(3, _server.CallsOf(ServerCallKind.Register).Count);
    }


    [Fact]
    public async Task One_mod_failing_does_not_take_the_rest_of_the_batch_with_it()
    {
        _uploader.OnUpload = link => link.Contains("fs25_broken")
            ? throw new IOException("The file is in use by another process.")
            : Task.CompletedTask;

        var result = await ImportAsync(
        [
            Local("FS25_Plough", "1.0"),
            Local("FS25_Broken", "1.0"),
            Local("FS25_Trailer", "1.0")
        ]);

        Assert.Equal(2, result.Succeeded.Count);

        var failure = Assert.Single(result.Unfinished);
        Assert.Equal(ModImportStatus.Failed, failure.Status);
        Assert.Equal(Mod("FS25_Broken"), failure.Identity.ModId);
        Assert.IsType<IOException>(failure.Exception);
    }

    [Fact]
    public async Task A_version_whose_predecessor_failed_is_placed_where_that_leaves_it()
    {
        _uploader.OnUpload = link => link.Contains("/1.0/")
            ? throw new IOException("The file is in use by another process.")
            : Task.CompletedTask;

        var result = await ImportAsync([Local("FS25_Plough", "1.0"), Local("FS25_Plough", "1.1")]);

        // 1.1 was going to be placed after 1.0, which never landed. The assertion catches that and
        // the recomputed placement does not mention it.
        Assert.Equal(Vs("1.1"), _server.VersionsOf(Mod("FS25_Plough")));
        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Succeeded).Status);
        Assert.Equal(ModImportStatus.Failed, Assert.Single(result.Unfinished).Status);
    }

    [Fact]
    public async Task A_version_two_sources_disagree_about_is_refused_when_nothing_can_be_asked()
    {
        var result = await ImportAsync([Conflicted(), Local("FS25_Trailer", "1.0")]);

        Assert.Equal(ModImportStatus.SourceConflict, Assert.Single(result.Unfinished).Status);
        Assert.DoesNotContain(_server.CallsOf(ServerCallKind.Link), x => x.ModId == Mod("FS25_Plough"));
        Assert.Single(result.Succeeded);
        Assert.Empty(result.Superseded);
    }

    /// <summary>
    /// The ordinary case, and the reason this is decided by hashing rather than by file size: a mod
    /// sitting in both the mod folder and Downloads is one file in two places, and there is nothing
    /// to choose between them.
    /// </summary>
    [Fact]
    public async Task Two_sources_holding_identical_bytes_are_never_asked_about()
    {
        var asked = false;

        var duplicated = Local("FS25_Plough", "1.0") with
        {
            FoundIn =
            [
                Occurrence(_downloads, "one build"),
                Occurrence(_game, "one build")
            ]
        };

        var result = await ImportAsync([duplicated], x => x with
        {
            ResolveSourceConflicts = (_, _) =>
            {
                asked = true;
                return Task.FromResult<IReadOnlyDictionary<ModVersionIdentity, string>?>(null);
            }
        });

        Assert.False(asked);
        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);

        // Nothing was chosen against, so nothing is due for the Recycle Bin - the copy that was not
        // uploaded is the same bytes as the one that was.
        Assert.Empty(result.Superseded);
    }

    [Fact]
    public async Task Choosing_between_disagreeing_sources_imports_that_file_and_supersedes_the_other()
    {
        var result = await ImportAsync([Conflicted()], x => x with
        {
            ResolveSourceConflicts = Choose("a different build of the same version")
        });

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);

        // The bytes that were chosen, not the first occurrence the catalog happened to list.
        Assert.Equal(
            await HashOfContent("a different build of the same version"),
            _server.RecordedHash(new ModVersionIdentity(Mod("FS25_Plough"), V("1.0"))));

        var superseded = Assert.Single(result.Superseded);

        Assert.Equal(Path.Combine(_downloads.Path, "FS25_Plough.zip"), superseded.FilePath);
    }

    [Fact]
    public async Task A_chosen_copy_is_uploaded_against_the_hash_it_was_chosen_by()
    {
        await ImportAsync([Conflicted()], x => x with
        {
            ResolveSourceConflicts = Choose("one build")
        });

        Assert.Equal([await HashOfContent("one build")], _uploader.ExpectedHashes);
    }

    [Fact]
    public async Task A_chosen_copy_registers_its_own_name_lock_and_metadata()
    {
        var version = Local("FS25_Plough", "1.0") with
        {
            FoundIn =
            [
                Occurrence(_downloads, "one build", name: "Plough", locked: false),
                Occurrence(_game, "a different build of the same version", name: "Plough Deluxe", locked: true)
            ]
        };

        await ImportAsync([version], x => x with
        {
            ResolveSourceConflicts = Choose("a different build of the same version")
        });

        var registration = _server.Registrations[version.Identity];

        Assert.Equal("Plough Deluxe", registration.DisplayName);
        Assert.True(registration.Locked);
        Assert.Equal("deluxe", Assert.Single(registration.Metadata.Attributes).Value);
        Assert.Equal(["fs25_deluxe_pack"], registration.Metadata.Dependencies);
    }

    [Fact]
    public async Task A_rejected_copy_in_a_game_folder_is_left_to_the_next_apply()
    {
        var result = await ImportAsync([Conflicted()], x => x with
        {
            ResolveSourceConflicts = Choose("one build")
        });

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);
        Assert.Empty(result.Superseded);
    }

    [Fact]
    public async Task A_version_somebody_else_registered_first_supersedes_nothing()
    {
        // The repo may now hold the very build that was chosen against.
        _server.BeforeRegister = identity =>
        {
            if (_server.VersionsOf(identity.ModId).Count == 0)
            {
                _server.RegisterElsewhere(identity, null, null);
            }

            return Task.CompletedTask;
        };

        var result = await ImportAsync([Conflicted()], x => x with
        {
            ResolveSourceConflicts = Choose("a different build of the same version")
        });

        Assert.Equal(ModImportStatus.ContentMismatch, Assert.Single(result.Items).Status);
        Assert.Empty(result.Superseded);
    }

    /// <summary>The server answers a registration of the same file as a success, which is also what a repeat after a lost answer gets.</summary>
    [Fact]
    public async Task The_same_file_registered_first_by_somebody_else_is_a_success()
    {
        var version = Local("FS25_Plough", "1.0");
        var hash = await HashOf(version);

        _server.BeforeRegister = identity =>
        {
            if (_server.VersionsOf(identity.ModId).Count == 0)
            {
                _server.RegisterSameFileElsewhere(identity, hash);
            }

            return Task.CompletedTask;
        };

        var result = await ImportAsync([version]);

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);
        Assert.Equal(Vs("1.0"), _server.VersionsOf(Mod("FS25_Plough")));
    }

    [Fact]
    public async Task A_file_that_changed_since_the_scan_is_refused_and_nothing_is_stored()
    {
        var version = Local("FS25_Plough", "1.0") with
        {
            FoundIn = [TestOccurrences.Create(_downloads, @"C:\Downloads\FS25_Plough.zip", 9, () => throw new ModFileChangedException(@"C:\Downloads\FS25_Plough.zip"))]
        };

        var result = await ImportAsync([version]);

        var item = Assert.Single(result.Items);
        Assert.Equal(ModImportStatus.Failed, item.Status);
        Assert.Equal("The file changed after it was scanned. Rescan and import again.", item.Message);
        Assert.Empty(_server.CallsOf(ServerCallKind.Register));
    }

    [Fact]
    public async Task Copies_are_checked_with_their_bytes_reported()
    {
        var reports = new List<ModImportProgress>();

        await ImportAsync([Conflicted()], x => x with
        {
            ResolveSourceConflicts = Choose("one build"),
            Progress = new InlineProgress<ModImportProgress>(y =>
            {
                lock (reports)
                {
                    reports.Add(y);
                }
            })
        });

        var total = "one build".Length + "a different build of the same version".Length;
        var checking = reports.Where(x => x.Phase is ModImportPhase.Checking).ToList();

        Assert.NotEmpty(checking);
        Assert.All(checking, x => Assert.Equal(total, x.TotalBytes));
        Assert.Equal(total, checking[^1].BytesTransferred);
    }

    [Fact]
    public async Task A_failed_refetch_reports_that_mod_and_keeps_the_rest_of_the_result()
    {
        _server.Seed(Mod("FS25_Plough"), "1.0", "4.0");

        var reads = 0;
        _server.BeforeGetMods = () => ++reads > 1 ? throw new HttpRequestException("the network blinked") : Task.CompletedTask;

        _server.BeforeRegister = identity =>
        {
            if (identity.VersionId == V("2.0") && _server.VersionsOf(identity.ModId).Count == 2)
            {
                _server.RegisterElsewhere(new ModVersionIdentity(Mod("FS25_Plough"), V("3.0")), V("1.0"), V("4.0"));
            }

            return Task.CompletedTask;
        };

        var result = await ImportAsync([Local("FS25_Plough", "2.0"), Local("FS25_Trailer", "1.0")]);

        var plough = result.Items.Single(x => x.Identity.ModId == Mod("FS25_Plough"));
        Assert.Equal(ModImportStatus.Failed, plough.Status);
        Assert.Equal("Could not read the repo's version order. Try again.", plough.Message);
        Assert.Equal(ModImportStatus.Registered, result.Items.Single(x => x.Identity.ModId == Mod("FS25_Trailer")).Status);
    }

    /// <summary>
    /// The choice costs nothing until the import it was for has actually landed. A version that was
    /// resolved and then failed leaves the repo holding neither file, and the copy on disk is all
    /// that is left of it.
    /// </summary>
    [Fact]
    public async Task A_resolved_version_that_fails_supersedes_nothing()
    {
        _uploader.OnUpload = _ => throw new IOException("the disk went away");

        var result = await ImportAsync([Conflicted()], x => x with
        {
            ResolveSourceConflicts = Choose("one build")
        });

        Assert.Equal(ModImportStatus.Failed, Assert.Single(result.Items).Status);
        Assert.Empty(result.Superseded);
    }

    [Fact]
    public async Task Declining_to_choose_skips_the_version_and_removes_nothing()
    {
        var result = await ImportAsync([Conflicted(), Local("FS25_Trailer", "1.0")], x => x with
        {
            ResolveSourceConflicts = (_, _) =>
                Task.FromResult<IReadOnlyDictionary<ModVersionIdentity, string>?>(null)
        });

        Assert.Equal(ModImportStatus.SourceConflict, Assert.Single(result.Unfinished).Status);
        Assert.Empty(result.Superseded);
        Assert.Single(result.Succeeded);
    }

    /// <summary>The dialog is asked once for the whole run, not once per disagreeing version.</summary>
    [Fact]
    public async Task Every_disagreeing_version_is_asked_about_in_one_go()
    {
        var calls = 0;

        var result = await ImportAsync(
            [Conflicted(), Conflicted("FS25_Trailer")],
            x => x with
            {
                ResolveSourceConflicts = (conflicts, _) =>
                {
                    calls++;

                    Assert.Equal(2, conflicts.Count);

                    return Task.FromResult<IReadOnlyDictionary<ModVersionIdentity, string>?>(
                        conflicts.ToDictionary(y => y.Version.Identity, y => y.Candidates[0].Key));
                }
            });

        Assert.Equal(1, calls);
        Assert.Equal(2, result.Succeeded.Count);
    }

    /// <summary>
    /// Files the user chose against, sent to the bin by the caller once its own work is done. A copy
    /// that has already gone is not a failure - somebody deleted it themselves, which is the outcome
    /// this was going to produce anyway.
    /// </summary>
    [Fact]
    public void Recycling_superseded_files_skips_the_ones_that_are_already_gone()
    {
        using var directory = new TempDirectory("import-superseded");

        var present = Path.Combine(directory.Path, "FS25_Plough.zip");
        var missing = Path.Combine(directory.Path, "FS25_Trailer.zip");

        File.WriteAllText(present, "rejected bytes");

        var recycled = _service.RecycleSuperseded(
        [
            new ModSupersededFile(new ModVersionIdentity(Mod("FS25_Plough"), V("1.0")), present, "Downloads"),
            new ModSupersededFile(new ModVersionIdentity(Mod("FS25_Trailer"), V("1.0")), missing, "Downloads")
        ]);

        Assert.Equal(1, recycled);
        Assert.False(File.Exists(present));
        Assert.Equal(["rejected bytes"], _recycleBin.Recycled);
    }

    [Fact]
    public async Task Cancelling_stops_the_import_before_anything_else_registers()
    {
        using var cancellation = new CancellationTokenSource();

        _uploader.OnUpload = _ =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        };

        var versions = Enumerable.Range(0, 5).Select(x => Local($"FS25_Mod{x}", "1.0")).ToList();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ImportAsync(versions, x => x with { MaxConcurrentMods = 1 }, cancellation.Token));

        Assert.Empty(_server.CallsOf(ServerCallKind.Register));
    }


    [Fact]
    public async Task Imagery_is_published_only_once_the_version_is_registered()
    {
        _imagery.OnPublish = (identity, mod) =>
        {
            Assert.Contains(identity.VersionId, _server.VersionsOf(identity.ModId));
            Assert.Equal(@"C:\Downloads\FS25_Plough.zip", mod.FilePath);

            return Task.CompletedTask;
        };

        await ImportAsync([Local("FS25_Plough", "1.0")]);

        Assert.Single(_imagery.Published);
    }

    [Fact]
    public async Task Imagery_that_will_not_publish_does_not_fail_the_version()
    {
        _imagery.OnPublish = (_, _) => throw new HttpRequestException("The image upload timed out.");

        var result = await ImportAsync([Local("FS25_Plough", "1.0")]);

        var item = Assert.Single(result.Items);
        Assert.Equal(ModImportStatus.Registered, item.Status);
        Assert.Contains("Images", item.Message);
        Assert.Equal(Vs("1.0"), _server.VersionsOf(Mod("FS25_Plough")));
    }


    [Fact]
    public async Task A_mod_needing_arbitration_is_skipped_without_holding_up_the_others()
    {
        _server.Seed(Mod("FS25_Awkward"), "1.0");

        var result = await ImportAsync(
        [
            Local("FS25_Plough", "1.0"),
            Local("FS25_Awkward", "v1")
        ]);

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Succeeded).Status);
        Assert.Equal(ModImportStatus.NeedsArbitration, Assert.Single(result.Unfinished).Status);
        Assert.Equal(Vs("1.0"), _server.VersionsOf(Mod("FS25_Awkward")));
    }

    [Fact]
    public async Task An_arbitrated_order_places_the_versions_the_comparer_could_not()
    {
        _server.Seed(Mod("FS25_Awkward"), "1.0");

        var result = await ImportAsync(
            [Local("FS25_Awkward", "v1")],
            x => x with
            {
                ResolveArbitration = (items, _) => Task.FromResult<IReadOnlyDictionary<ModKey, IReadOnlyList<ModVersionKey>>?>(
                    items.ToDictionary(item => item.ModId, IReadOnlyList<ModVersionKey> (_) => Vs("v1", "1.0")))
            });

        Assert.Equal(ModImportStatus.Registered, Assert.Single(result.Items).Status);
        Assert.Equal(Vs("v1", "1.0"), _server.VersionsOf(Mod("FS25_Awkward")));
    }


    private Task<ModImportResult> ImportAsync(
        IReadOnlyList<CatalogModVersion> versions,
        Func<ModImportRequest, ModImportRequest>? configure = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ModImportRequest(_server.RepoId, versions, DefaultModVersionComparer.Instance)
        {
            // The game source's folder, so every test in here runs with store seeding live -
            // the point of which is that it is invisible: nothing about an import changes.
            ModFolders = [_game.Path]
        };

        return _service.ImportAsync(configure?.Invoke(request) ?? request, cancellationToken);
    }

    private static async Task<string> HashOf(CatalogModVersion version)
    {
        using var content = version.OpenStream!();

        return await ModContentHasher.ComputeAsync(content, CancellationToken.None);
    }

    /// <summary>
    /// One version that two sources hold genuinely different files for - the only shape that ever
    /// reaches the picker.
    /// </summary>
    private static CatalogModVersion Conflicted(string modId = "FS25_Plough")
    {
        return Local(modId, "1.0") with
        {
            FoundIn =
            [
                Occurrence(_downloads, "one build", modId),
                Occurrence(_game, "a different build of the same version", modId)
            ]
        };
    }

    /// <summary>Answers the picker with whichever candidate holds the given bytes.</summary>
    private static ModSourceConflictResolver Choose(string content)
    {
        return async (conflicts, cancellationToken) =>
        {
            var wanted = await HashOfContent(content);

            return conflicts.ToDictionary(
                x => x.Version.Identity,
                x => x.Candidates.Single(y => y.ContentHash == wanted).Key);
        };
    }

    private static Task<string> HashOfContent(string content)
        => ModContentHasher.ComputeAsync(new MemoryStream(Encoding.UTF8.GetBytes(content)), CancellationToken.None);

    private static CatalogModVersion Local(string modId, string version, string content = "mod bytes", ModSource? source = null)

    {
        return new CatalogModVersion(Mod(modId), V(version), modId, "A mod.", IsLocal: true, IsOnServer: false, Locked: false)
        {
            FoundIn = [Occurrence(source ?? _downloads, $"{content} of {modId} {version}", modId, version)]
        };
    }

    private static ModOccurrence Occurrence(
        ModSource source,
        string content,
        string modId = "FS25_Plough",
        string version = "1.0",
        string? name = null,
        bool locked = false)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var occurrence = TestOccurrences.Create(source, Path.Combine(source.Path, $"{modId}.zip"), bytes.Length, () => new MemoryStream(bytes), modId, version, name);

        return name is null
            ? occurrence
            : occurrence with
            {
                Mod = occurrence.Mod with
                {
                    Locked = locked,
                    Attributes = [new ModAttribute("edition", locked ? "deluxe" : "plain")],
                    Dependencies = [ModKey.From(locked ? "fs25_deluxe_pack" : "fs25_plain_pack")]
                }
            };
    }
}
