using Microsoft.Extensions.Logging.Abstractions;
using ModsDude.Client.Core.Exceptions;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Core.Profiles;
using ModsDude.Client.Core.Tests.Stores;

namespace ModsDude.Client.Core.Tests.Profiles;

public class ProfileStoreTests
{
    private static readonly Guid _repoId = Guid.NewGuid();
    private static readonly Guid _otherRepoId = Guid.NewGuid();


    [Fact]
    public async Task A_read_fills_the_repos_list_and_its_profiles_are_found_by_repo_and_id()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);

        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);

        Assert.True(harness.Store.IsLoaded(_repoId));
        Assert.Equal("Season 4", Assert.Single(harness.Store.Live(_repoId)).Name);
        Assert.Equal(3, harness.Store.Find(_repoId, season.Id)?.HeadRevision);
        Assert.Null(harness.Store.Find(_otherRepoId, season.Id));
        Assert.Null(harness.Store.Find(_repoId, null));
    }

    [Fact]
    public async Task Two_repos_are_held_side_by_side()
    {
        var harness = new Harness();
        var mine = harness.Add(_repoId, "Mine", 1);
        var theirs = harness.Add(_otherRepoId, "Theirs", 7);

        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        await harness.Store.RefreshAsync(_otherRepoId, CancellationToken.None);

        Assert.Equal(1, harness.Store.GetHeadRevision(new ActiveProfile(_repoId, mine.Id)));
        Assert.Equal(7, harness.Store.GetHeadRevision(new ActiveProfile(_otherRepoId, theirs.Id)));
        Assert.Equal(new[] { _repoId, _otherRepoId }.Order(), harness.Store.LoadedRepos);
    }

    [Fact]
    public async Task A_read_updates_the_profiles_it_holds_in_place()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var held = harness.Store.Find(_repoId, season.Id)!;
        var changed = new List<string?>();
        held.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        season.Name = "Season 5";
        season.HeadRevision = 4;
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);

        Assert.Same(held, harness.Store.Find(_repoId, season.Id));
        Assert.Equal("Season 5", held.Name);
        Assert.Equal([nameof(Profile.Name), nameof(Profile.HeadRevision)], changed);
    }

    [Fact]
    public async Task A_read_that_finds_nothing_new_announces_nothing()
    {
        var harness = new Harness();
        harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var announced = harness.Announced();

        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);

        Assert.Empty(announced);
    }

    [Fact]
    public async Task A_saved_revision_becomes_the_head_the_drift_check_compares_against()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var announced = harness.Announced();

        await harness.Store.ApplyRevisionSavedAsync(_repoId, season.Id, 4);
        await harness.Store.ApplyRevisionSavedAsync(_repoId, season.Id, 4);

        Assert.Equal(4, harness.Store.GetHeadRevision(new ActiveProfile(_repoId, season.Id)));
        Assert.Equal([_repoId], announced);
    }

    [Fact]
    public async Task A_revision_saved_for_a_profile_not_held_is_ignored()
    {
        var harness = new Harness();
        var announced = harness.Announced();

        await harness.Store.ApplyRevisionSavedAsync(_repoId, Guid.NewGuid(), 4);

        Assert.Empty(announced);
        Assert.Empty(harness.Store.Live(_repoId));
    }

    [Fact]
    public async Task A_profile_created_while_the_list_was_being_read_is_listed_once()
    {
        var harness = new Harness();
        var gate = harness.Server.Hold();
        Profile? announced = null;
        harness.Store.ProfileCreated += x => announced = x;

        var read = harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var created = await harness.Store.CreateAsync(_repoId, Guid.NewGuid(), "New", null, CancellationToken.None);
        gate.SetResult();
        await read;

        Assert.Same(created, Assert.Single(harness.Store.Live(_repoId)));
        Assert.Same(created, announced);
    }

    /// <summary>A retry or a second click after the first create's answer was lost.</summary>
    [Fact]
    public async Task Creating_again_with_the_same_request_id_holds_one_profile()
    {
        var harness = new Harness();
        var requestId = Guid.NewGuid();

        var first = await harness.Store.CreateAsync(_repoId, requestId, "New", null, CancellationToken.None);
        var second = await harness.Store.CreateAsync(_repoId, requestId, "New", null, CancellationToken.None);

        Assert.Same(first, second);
        Assert.Same(first, Assert.Single(harness.Store.Live(_repoId)));
    }

    [Fact]
    public async Task Renaming_updates_the_held_profile()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var held = harness.Store.Find(_repoId, season.Id)!;

        await harness.Store.RenameAsync(held, "Harvest", CancellationToken.None);

        Assert.Equal("Harvest", held.Name);
    }

    /// <summary>
    /// Somebody else renamed it since this client read it, so the rename is refused rather than writing
    /// over theirs - and the profile is read again, so looking again shows their name.
    /// </summary>
    [Fact]
    public async Task A_rename_made_against_an_old_version_is_refused_and_the_profile_read_again()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var held = harness.Store.Find(_repoId, season.Id)!;

        season.Name = "Theirs";
        season.Version++;

        await Assert.ThrowsAsync<UserFriendlyException>(() => harness.Store.RenameAsync(held, "Mine", CancellationToken.None));

        Assert.Equal("Theirs", held.Name);
        Assert.Equal("Theirs", season.Name);
    }

    [Fact]
    public async Task A_rename_against_the_version_held_goes_through_and_moves_it_on()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var held = harness.Store.Find(_repoId, season.Id)!;

        await harness.Store.RenameAsync(held, "Harvest", CancellationToken.None);
        await harness.Store.RenameAsync(held, "Winter", CancellationToken.None);

        Assert.Equal("Winter", held.Name);
        Assert.Equal(2, held.Version);
    }

    [Fact]
    public async Task Archiving_takes_the_profile_out_of_the_live_list_and_restoring_puts_it_back()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);

        await harness.Store.ArchiveAsync(harness.Store.Find(_repoId, season.Id)!, CancellationToken.None);

        Assert.Empty(harness.Store.Live(_repoId));
        Assert.Null(harness.Store.Find(_repoId, season.Id));

        var restored = await harness.Store.RestoreAsync(_repoId, season.Id, "Season 4 again", CancellationToken.None);

        Assert.Same(restored, Assert.Single(harness.Store.Live(_repoId)));
        Assert.Equal("Season 4 again", restored.Name);
    }

    [Fact]
    public async Task A_read_moves_the_ignore_list_version_and_announces_it()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var held = harness.Store.Find(_repoId, season.Id)!;
        var changed = new List<string?>();
        held.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var announced = harness.Announced();

        season.IgnoreListVersion = 2;
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);

        Assert.Equal(2, held.IgnoreListVersion);
        Assert.Equal([nameof(Profile.IgnoreListVersion)], changed);
        Assert.Equal([_repoId], announced);
    }

    [Fact]
    public async Task Archived_profiles_are_read_only_when_asked_for_and_then_kept_up_with()
    {
        var harness = new Harness();
        harness.Add(_repoId, "Season 4", 3);
        var old = harness.AddArchived(_repoId, "Season 1");

        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);

        Assert.Equal(0, harness.Server.ArchivedReads);
        Assert.Empty(harness.Store.Archived(_repoId));

        await harness.Store.EnsureArchivedLoadedAsync(_repoId, CancellationToken.None);
        await harness.Store.EnsureArchivedLoadedAsync(_repoId, CancellationToken.None);

        Assert.Equal(old.Id, Assert.Single(harness.Store.Archived(_repoId)).Id);
        Assert.Equal(1, harness.Server.ArchivedReads);

        old.Name = "Season one";
        var announced = harness.Announced();
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);

        Assert.Equal("Season one", Assert.Single(harness.Store.Archived(_repoId)).Name);
        Assert.Equal(2, harness.Server.ArchivedReads);
        Assert.Equal([_repoId], announced);
    }

    [Fact]
    public async Task Archived_profiles_held_follow_an_archive_a_restore_and_a_delete()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        await harness.Store.EnsureArchivedLoadedAsync(_repoId, CancellationToken.None);

        await harness.Store.ArchiveAsync(harness.Store.Find(_repoId, season.Id)!, CancellationToken.None);

        Assert.Equal(season.Id, Assert.Single(harness.Store.Archived(_repoId)).Id);

        await harness.Store.RestoreAsync(_repoId, season.Id, null, CancellationToken.None);

        Assert.Empty(harness.Store.Archived(_repoId));

        await harness.Store.ArchiveAsync(harness.Store.Find(_repoId, season.Id)!, CancellationToken.None);
        await harness.Store.DeleteAsync(_repoId, season.Id, CancellationToken.None);

        Assert.Empty(harness.Store.Archived(_repoId));
        Assert.Empty(harness.Store.Live(_repoId));
    }

    [Fact]
    public async Task Archived_profiles_not_held_are_not_read_after_a_write()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);

        await harness.Store.ArchiveAsync(harness.Store.Find(_repoId, season.Id)!, CancellationToken.None);

        Assert.Equal(0, harness.Server.ArchivedReads);
    }

    /// <summary>The archive went through, so a caller told otherwise would not take its own next step.</summary>
    [Fact]
    public async Task An_archive_that_landed_succeeds_even_where_the_read_after_it_fails()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        await harness.Store.EnsureArchivedLoadedAsync(_repoId, CancellationToken.None);
        harness.Server.FailArchivedReads = true;

        await harness.Store.ArchiveAsync(harness.Store.Find(_repoId, season.Id)!, CancellationToken.None);

        Assert.Empty(harness.Store.Live(_repoId));
        Assert.NotNull(season.ArchivedAt);
    }

    [Fact]
    public async Task A_user_change_drops_the_archived_profiles()
    {
        var harness = new Harness();
        harness.AddArchived(_repoId, "Season 1");
        await harness.Store.EnsureArchivedLoadedAsync(_repoId, CancellationToken.None);
        var announced = harness.Announced();

        harness.Store.ClearUserState();

        Assert.Empty(harness.Store.Archived(_repoId));
        Assert.Equal([_repoId], announced);

        await harness.Store.EnsureArchivedLoadedAsync(_repoId, CancellationToken.None);

        Assert.Equal(2, harness.Server.ArchivedReads);
    }

    /// <summary>A history or an ignore list can change while the profile rows stay the same, so pages beside them are told on every read.</summary>
    [Fact]
    public async Task Every_read_of_a_repos_profiles_is_announced_even_when_nothing_changed()
    {
        var harness = new Harness();
        harness.Add(_repoId, "Season 4", 3);
        var reread = new List<Guid>();
        harness.Store.Reread += reread.Add;

        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var changed = harness.Announced();
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);

        Assert.Equal([_repoId, _repoId], reread);
        Assert.Empty(changed);
    }

    [Fact]
    public async Task Restoring_a_revision_moves_the_head()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var held = harness.Store.Find(_repoId, season.Id)!;

        var restored = await harness.Store.RestoreRevisionAsync(held, Guid.NewGuid(), 1, basedOn: 3, CancellationToken.None);

        Assert.Equal(4, restored.Number);
        Assert.Equal(4, held.HeadRevision);
        Assert.Equal(3, Assert.Single(harness.Server.RevisionRestores).BasedOn);
    }

    [Fact]
    public async Task A_restore_sends_the_request_id_it_is_given()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var held = harness.Store.Find(_repoId, season.Id)!;
        var requestId = Guid.NewGuid();

        await harness.Store.RestoreRevisionAsync(held, requestId, 1, basedOn: 3, CancellationToken.None);

        Assert.Equal(requestId, Assert.Single(harness.Server.RevisionRestores).RequestId);
    }

    /// <summary>
    /// Somebody saved while the history was on screen. The restore is refused rather than undoing a
    /// save nobody here has seen, and the store reads the profiles again so the newer head shows.
    /// </summary>
    [Fact]
    public async Task A_restore_based_on_an_old_head_is_refused_and_the_list_is_read_again()
    {
        var harness = new Harness();
        var season = harness.Add(_repoId, "Season 4", 3);
        await harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        var held = harness.Store.Find(_repoId, season.Id)!;
        season.HeadRevision = 4;

        await Assert.ThrowsAsync<UserFriendlyException>(
            () => harness.Store.RestoreRevisionAsync(held, Guid.NewGuid(), 1, basedOn: 3, CancellationToken.None));

        Assert.Equal(4, held.HeadRevision);
        Assert.Equal(4, season.HeadRevision);
    }

    [Fact]
    public async Task A_read_still_out_when_the_user_changes_lists_nothing_of_theirs()
    {
        var harness = new Harness();
        harness.Add(_repoId, "Season 4", 3);
        var gate = harness.Server.Hold();

        var read = harness.Store.RefreshAsync(_repoId, CancellationToken.None);
        harness.Store.ClearUserState();
        gate.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Empty(harness.Store.Live(_repoId));
        Assert.False(harness.Store.IsLoaded(_repoId));
        Assert.Empty(harness.Store.LoadedRepos);
    }

    [Fact]
    public async Task Ensuring_a_repo_is_loaded_reads_it_once()
    {
        var harness = new Harness();
        harness.Add(_repoId, "Season 4", 3);

        await harness.Store.EnsureLoadedAsync(_repoId, CancellationToken.None);
        await harness.Store.EnsureLoadedAsync(_repoId, CancellationToken.None);

        Assert.Equal(1, harness.Server.Reads);
    }


    private sealed class Harness
    {
        public Harness()
        {
            Store = new ProfileStore(Server, InlineStoreDispatcher.Instance, NullLogger<ProfileStore>.Instance);
        }

        public FakeProfilesServer Server { get; } = new();
        public ProfileStore Store { get; }

        public ProfileDto Add(Guid repoId, string name, int head)
        {
            var profile = new ProfileDto { Id = Guid.NewGuid(), RepoId = repoId, Name = name, HeadRevision = head };
            Server.Profiles.Add(profile);

            return profile;
        }

        public ProfileDto AddArchived(Guid repoId, string name)
        {
            var profile = Add(repoId, name, 1);
            profile.ArchivedAt = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);

            return profile;
        }

        public List<Guid> Announced()
        {
            var announced = new List<Guid>();
            Store.Changed += announced.Add;

            return announced;
        }
    }
}
