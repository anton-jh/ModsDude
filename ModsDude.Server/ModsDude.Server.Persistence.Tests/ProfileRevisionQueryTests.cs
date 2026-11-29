using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Persistence.Tests;

/// <summary>
/// What a profile's history costs to read and what the database will let it hold. Provider
/// questions: the pins are an owned collection of an entity that is itself keyed by three
/// columns, the reads project out of it without materializing a revision, and the rule that one
/// revision pins each mod once is a unique index rather than anything the model can enforce across
/// two contexts.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public class ProfileRevisionQueryTests(DatabaseFixture fixture)
{
    private static readonly DateTimeOffset _timestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly UserId _author = new("author");
    private static readonly ModId _modId = new("FS25_TestMod");


    [Fact]
    public async Task A_revision_answers_with_what_it_pinned_rather_than_with_what_the_profile_pins_now()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");

        using var dbContext = fixture.CreateDbContext();

        var first = await dbContext.ProfileRevisions.GetPinsAsync(repoId, profileId, new RevisionNumber(1), CancellationToken.None);
        var second = await dbContext.ProfileRevisions.GetPinsAsync(repoId, profileId, new RevisionNumber(2), CancellationToken.None);

        Assert.Equal("1.0.0", Assert.Single(first).VersionId.Value);
        Assert.Equal("2.0.0", Assert.Single(second).VersionId.Value);
    }

    /// <summary>
    /// The unique index is per revision, not per profile. Without that, a profile could never pin a
    /// mod at a version any of its earlier revisions already used - which is what every rollback is.
    /// </summary>
    [Fact]
    public async Task Two_revisions_of_one_profile_may_pin_the_same_mod_at_the_same_version()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");
        await GivenAFurtherRevisionPinning(repoId, profileId, "1.0.0");

        using var dbContext = fixture.CreateDbContext();

        var restored = await dbContext.ProfileRevisions.GetPinsAsync(repoId, profileId, new RevisionNumber(3), CancellationToken.None);

        Assert.Equal("1.0.0", Assert.Single(restored).VersionId.Value);
    }

    [Fact]
    public async Task The_head_a_profile_reports_is_the_revision_that_was_last_written()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");

        using var dbContext = fixture.CreateDbContext();

        var profile = await dbContext.Profiles.GetAsync(repoId, profileId, CancellationToken.None);

        Assert.Equal(new RevisionNumber(2), profile!.HeadRevision);
    }

    [Fact]
    public async Task A_revision_the_profile_does_not_have_reads_as_absent_rather_than_throwing()
    {
        var repoId = await GivenARepoWithAMod("1.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        using var dbContext = fixture.CreateDbContext();

        Assert.False(await dbContext.ProfileRevisions.ExistsAsync(repoId, profileId, new RevisionNumber(7), CancellationToken.None));
        Assert.Empty(await dbContext.ProfileRevisions.GetPinsAsync(repoId, profileId, new RevisionNumber(7), CancellationToken.None));
    }

    /// <summary>
    /// Sync reads a profile's pins rather than the repo's mod list, so the hash has to come
    /// back with them - joined from a revision's owned collection to the version each pin names.
    /// </summary>
    [Fact]
    public async Task Pin_rows_carry_what_sync_needs_of_the_version_they_name()
    {
        var repoId = await GivenARepoWithAMod("1.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0", locked: true);

        using var dbContext = fixture.CreateDbContext();

        var rows = await dbContext.ProfileRevisions.GetPinRowsAsync(dbContext.ModVersions, repoId, profileId, new RevisionNumber(1), CancellationToken.None);
        var row = Assert.Single(rows);

        Assert.Equal(TestHashes.Of("1.0.0"), row.ContentHash);
        Assert.Equal($"{_modId.Value}.zip", row.FileName);
        Assert.Equal(1024, row.SizeBytes);
        Assert.True(row.Locked);
    }

    /// <summary>
    /// The history listing, which is a provider question and nothing else: it orders by a value
    /// object, windows the result, and projects into a constructor-bound record. Ordering <em>after</em>
    /// that projection asks the provider to map a record member back to a column, which it refuses -
    /// and that refusal is a runtime exception on the page rather than a build error, which is what
    /// this test exists to turn back into a red test.
    /// </summary>
    [Fact]
    public async Task The_history_reads_newest_first()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");
        await GivenAFurtherRevisionPinning(repoId, profileId, "1.0.0");

        using var dbContext = fixture.CreateDbContext();

        var history = (await dbContext.ProfileRevisions.GetHistoryAsync(repoId, profileId, null, 50, CancellationToken.None)).Items;

        Assert.Equal([3, 2, 1], history.Select(x => x.Number.Value));
    }

    /// <summary>
    /// Pruning leaves gaps in the numbers, so the next page starts below the last number read rather
    /// than at an offset, and whether more follow is read rather than inferred from the head.
    /// </summary>
    [Fact]
    public async Task The_history_is_read_by_keyset_across_pruned_gaps()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");
        await GivenAFurtherRevisionPinning(repoId, profileId, "1.0.0");
        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");

        using var dbContext = fixture.CreateDbContext();

        await dbContext.ProfileRevisions.DeleteRevisionsAsync(repoId, profileId, [new RevisionNumber(2)], CancellationToken.None);

        var first = await dbContext.ProfileRevisions.GetHistoryAsync(repoId, profileId, null, 2, CancellationToken.None);
        var second = await dbContext.ProfileRevisions.GetHistoryAsync(repoId, profileId, first.Items[^1].Number, 2, CancellationToken.None);
        var whole = await dbContext.ProfileRevisions.GetHistoryAsync(repoId, profileId, null, 3, CancellationToken.None);

        Assert.Equal([4, 3], first.Items.Select(x => x.Number.Value));
        Assert.True(first.HasMore);
        Assert.Equal([1], second.Items.Select(x => x.Number.Value));
        Assert.False(second.HasMore);
        Assert.Equal([4, 3, 1], whole.Items.Select(x => x.Number.Value));
        Assert.False(whole.HasMore);
    }

    [Fact]
    public async Task A_revision_saved_between_pages_is_not_read_again()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");
        await GivenAFurtherRevisionPinning(repoId, profileId, "1.0.0");

        using var dbContext = fixture.CreateDbContext();

        var first = await dbContext.ProfileRevisions.GetHistoryAsync(repoId, profileId, null, 2, CancellationToken.None);

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");

        var second = await dbContext.ProfileRevisions.GetHistoryAsync(repoId, profileId, first.Items[^1].Number, 2, CancellationToken.None);

        Assert.Equal([3, 2], first.Items.Select(x => x.Number.Value));
        Assert.Equal([1], second.Items.Select(x => x.Number.Value));
    }

    /// <summary>
    /// Everything the history renders comes off the revision's own row, so none of it may arrive
    /// null or zero through the projection - the counts especially, which are a complex property
    /// flattened into three columns.
    /// </summary>
    [Fact]
    public async Task A_history_row_carries_what_the_revision_recorded_about_itself()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0", "Pre-harvest freeze");

        using var dbContext = fixture.CreateDbContext();

        var history = (await dbContext.ProfileRevisions.GetHistoryAsync(repoId, profileId, null, 50, CancellationToken.None)).Items;
        var latest = history[0];

        Assert.Equal("Pre-harvest freeze", latest.Label);
        Assert.Equal(_author, latest.CreatedBy);
        Assert.Equal(ProfileRevisionOrigin.Saved, latest.Origin);
        Assert.Equal(1, latest.ModCount);

        // The mod moved version, which is a change rather than an addition and a removal.
        Assert.Equal((0, 1, 0), (latest.Added, latest.Changed, latest.Removed));
    }

    [Fact]
    public async Task A_restore_records_the_revision_it_came_from()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");
        await GivenARestoreOf(repoId, profileId, new RevisionNumber(1));

        using var dbContext = fixture.CreateDbContext();

        var restored = await dbContext.ProfileRevisions.GetRowAsync(repoId, profileId, new RevisionNumber(3), CancellationToken.None);

        Assert.Equal(ProfileRevisionOrigin.Restored, restored!.Origin);
        Assert.Equal(new RevisionNumber(1), restored.SourceRevision);
    }

    [Fact]
    public async Task A_revision_the_profile_does_not_have_has_no_row()
    {
        var repoId = await GivenARepoWithAMod("1.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        using var dbContext = fixture.CreateDbContext();

        Assert.Null(await dbContext.ProfileRevisions.GetRowAsync(repoId, profileId, new RevisionNumber(7), CancellationToken.None));
    }

    /// <summary>
    /// The other half of a history row. A join would have to produce a nullable value object inside
    /// a projection, so the names come back in a second query keyed by a value-object id - which is
    /// a <c>Contains</c> the provider has to translate.
    /// </summary>
    [Fact]
    public async Task Authors_are_named_by_a_second_query_keyed_on_their_ids()
    {
        var repoId = await GivenARepoWithAMod("1.0.0");
        var userId = new UserId($"user-{Guid.NewGuid()}");

        using (var dbContext = fixture.CreateDbContext())
        {
            dbContext.Users.Add(TestTags.WithTestTag(new User(userId, new DisplayName("Anton"), DateTimeOffset.UtcNow)));

            await dbContext.SaveChangesAsync(CancellationToken.None);
        }

        using var verification = fixture.CreateDbContext();

        var names = await verification.Users.GetNameplatesAsync([userId, new UserId("nobody")], CancellationToken.None);

        Assert.Equal("Anton", names[userId].DisplayName.Value);

        // An id with no row is absent rather than an error: the history falls back to the id, which
        // is what the migrated revisions recorded as their author.
        Assert.False(names.ContainsKey(new UserId("nobody")));
    }

    /// <summary>
    /// What every save runs to check that its pins name registered versions. Two <c>IN</c> lists over
    /// value-object ids, so this checks that it translates.
    /// </summary>
    [Fact]
    public async Task The_versions_a_save_names_are_checked_in_one_query()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");

        using var dbContext = fixture.CreateDbContext();

        var keys = await dbContext.ModVersions.GetExistingKeysAsync(
            repoId,
            [_modId],
            [new ModVersionId("1.0.0"), new ModVersionId("3.0.0")],
            CancellationToken.None);

        Assert.Equal((_modId, new ModVersionId("1.0.0")), Assert.Single(keys));
    }

    [Fact]
    public async Task Versions_of_another_repo_do_not_exist_for_a_save()
    {
        await GivenARepoWithAMod("1.0.0");
        var repoId = await GivenARepoWithAMod();

        using var dbContext = fixture.CreateDbContext();

        Assert.Empty(await dbContext.ModVersions.GetExistingKeysAsync(repoId, [_modId], [new ModVersionId("1.0.0")], CancellationToken.None));
    }

    [Fact]
    public async Task Naming_no_versions_reads_nothing_at_all()
    {
        var repoId = await GivenARepoWithAMod("1.0.0");

        using var dbContext = fixture.CreateDbContext();

        Assert.Empty(await dbContext.ModVersions.GetExistingKeysAsync(repoId, [], [], CancellationToken.None));
    }

    [Fact]
    public async Task Deleting_a_profile_takes_its_whole_history_with_it()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");

        using (var dbContext = fixture.CreateDbContext())
        {
            var profile = await dbContext.Profiles.GetAsync(repoId, profileId, CancellationToken.None);

            dbContext.Profiles.Remove(profile!);

            await dbContext.SaveChangesAsync(CancellationToken.None);
        }

        using var verification = fixture.CreateDbContext();

        Assert.Empty(await verification.ProfileRevisions
            .Where(x => x.RepoId == repoId && x.ProfileId == profileId)
            .Select(x => x.Number)
            .ToListAsync(CancellationToken.None));
    }


    /// <summary>
    /// What a refused delete needs in order to be actionable: which revisions, not merely that some
    /// exist. A version pinned once and then moved past is still pinned by the revision that pinned
    /// it, which is exactly the case naming only the profile would hide.
    /// </summary>
    [Fact]
    public async Task Dependent_revisions_name_every_revision_that_ever_pinned_a_version()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");
        await GivenAFurtherRevisionPinning(repoId, profileId, "1.0.0");

        using var dbContext = fixture.CreateDbContext();

        var rows = await dbContext.ProfileRevisions.GetDependentRevisionsAsync(
            repoId, _modId, new ModVersionId("1.0.0"), 100, CancellationToken.None);

        Assert.Equal([1, 3], rows.Select(x => x.Revision.Value).Order());
        Assert.All(rows, x => Assert.Equal(profileId, x.ProfileId));
    }

    /// <summary>Deleting a mod is a different question from deleting one of its versions.</summary>
    [Fact]
    public async Task Dependent_revisions_for_a_whole_mod_cover_every_version_of_it()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");

        using var dbContext = fixture.CreateDbContext();

        var rows = await dbContext.ProfileRevisions.GetDependentRevisionsAsync(
            repoId, _modId, null, 100, CancellationToken.None);

        Assert.Equal([1, 2], rows.Select(x => x.Revision.Value).Order());
    }

    [Fact]
    public async Task Dependent_revisions_stop_at_the_limit_they_are_given()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "1.0.0");
        await GivenAFurtherRevisionPinning(repoId, profileId, "1.0.0");

        using var dbContext = fixture.CreateDbContext();

        var rows = await dbContext.ProfileRevisions.GetDependentRevisionsAsync(
            repoId, _modId, new ModVersionId("1.0.0"), 2, CancellationToken.None);

        Assert.Equal(2, rows.Count);
    }

    /// <summary>
    /// The point of pruning: a version nothing pins any more can be deleted, and the pin rows
    /// have to actually go for the foreign key to agree.
    /// </summary>
    [Fact]
    public async Task Pruning_a_revision_takes_its_pins_with_it()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");

        using (var dbContext = fixture.CreateDbContext())
        {
            await dbContext.ProfileRevisions.DeleteRevisionsAsync(
                repoId, profileId, [new RevisionNumber(1)], CancellationToken.None);
        }

        using (var dbContext = fixture.CreateDbContext())
        {
            var dependents = await dbContext.ProfileRevisions.GetDependentRevisionsAsync(
                repoId, _modId, new ModVersionId("1.0.0"), 100, CancellationToken.None);

            Assert.Empty(dependents);

            // And the version it was holding is now deletable, which is the whole reason to prune.
            Assert.False(await dbContext.ProfileRevisions.IsVersionPinnedAsync(
                repoId, _modId, new ModVersionId("1.0.0"), CancellationToken.None));
        }
    }

    /// <summary>
    /// Numbers are not renumbered. A gap is the correct outcome: a revision number exists to be said
    /// out loud, and renumbering would make yesterday's sentence point at a different mod list.
    /// </summary>
    [Fact]
    public async Task Pruning_leaves_a_gap_rather_than_renumbering()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0");
        await GivenAFurtherRevisionPinning(repoId, profileId, "1.0.0");

        using (var dbContext = fixture.CreateDbContext())
        {
            await dbContext.ProfileRevisions.DeleteRevisionsAsync(
                repoId, profileId, [new RevisionNumber(2)], CancellationToken.None);
        }

        using (var dbContext = fixture.CreateDbContext())
        {
            var history = (await dbContext.ProfileRevisions.GetHistoryAsync(repoId, profileId, null, 50, CancellationToken.None)).Items;

            Assert.Equal([3, 1], history.Select(x => x.Number.Value));
        }
    }

    [Fact]
    public async Task Only_the_revisions_that_exist_are_reported_as_existing()
    {
        var repoId = await GivenARepoWithAMod("1.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        using var dbContext = fixture.CreateDbContext();

        var existing = await dbContext.ProfileRevisions.GetExistingAsync(
            repoId, profileId, [new RevisionNumber(1), new RevisionNumber(7)], CancellationToken.None);

        Assert.Equal([1], existing.Select(x => x.Value));
    }

    /// <summary>
    /// The date rides on the pin row and is read back off it: written by the revision that
    /// first pinned the version, carried by every revision after that keeps it, and started again by
    /// the one that moves it. The carry is decided from what <see cref="ProfileRevisionExtensions.GetPinsAsync"/>
    /// returns, which is why it is asserted through the database rather than the domain.
    /// </summary>
    [Fact]
    public async Task A_mods_date_is_carried_by_revisions_that_keep_its_version_and_restarted_by_one_that_moves_it()
    {
        var repoId = await GivenARepoWithAMod("1.0.0", "2.0.0");
        var first = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var profileId = await GivenAProfilePinning(repoId, "1.0.0", at: first);

        await GivenAFurtherRevisionPinning(repoId, profileId, "1.0.0", at: first.AddDays(1));
        await GivenAFurtherRevisionPinning(repoId, profileId, "2.0.0", at: first.AddDays(2));

        using var dbContext = fixture.CreateDbContext();

        var rows = await dbContext.ProfileRevisions.GetPinRowsAsync(dbContext.ModVersions, repoId, profileId, new RevisionNumber(2), CancellationToken.None);
        Assert.Equal(first, Assert.Single(rows).Added);

        rows = await dbContext.ProfileRevisions.GetPinRowsAsync(dbContext.ModVersions, repoId, profileId, new RevisionNumber(3), CancellationToken.None);
        Assert.Equal(first.AddDays(2), Assert.Single(rows).Added);
    }

    private async Task<RepoId> GivenARepoWithAMod(params string[] versionIds)
    {
        using var dbContext = fixture.CreateDbContext();

        var userId = new UserId($"user-{Guid.NewGuid()}");
        var user = new User(userId, new DisplayName(userId.Value), DateTimeOffset.UtcNow);
        var repo = new Repo(new RepoName($"repo-{Guid.NewGuid()}"), DateTimeOffset.UtcNow, user)
        {
            AdapterData = new AdapterData(new AdapterIdentifier("_test@1"), new AdapterConfiguration("{}"))
        };

        dbContext.Users.Add(user);
        dbContext.Repos.Add(repo);
        dbContext.ModVersions.AddRange(versionIds.Select((versionId, index) => CreateVersion(repo.Id, versionId, index)));

        await dbContext.SaveChangesAsync(CancellationToken.None);

        return repo.Id;
    }

    private async Task<ProfileId> GivenAProfilePinning(RepoId repoId, string versionId, bool locked = false, DateTimeOffset? at = null)
    {
        using var dbContext = fixture.CreateDbContext();

        var profile = new Profile(repoId, new ProfileName($"profile-{Guid.NewGuid()}"), DateTimeOffset.UtcNow, new ProfileCreateRequestId(Guid.NewGuid()));

        var revision = profile.CreateRevision(
            [Pin(versionId, locked)],
            [],
            _author,
            at ?? DateTimeOffset.UtcNow,
            origin: ProfileRevisionOrigin.Created);

        dbContext.Profiles.Add(profile);
        dbContext.ProfileRevisions.Add(revision);

        await dbContext.SaveChangesAsync(CancellationToken.None);

        return profile.Id;
    }

    private async Task GivenAFurtherRevisionPinning(RepoId repoId, ProfileId profileId, string versionId, string? label = null, DateTimeOffset? at = null)
    {
        using var dbContext = fixture.CreateDbContext();

        var profile = (await dbContext.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!;
        var previous = await dbContext.ProfileRevisions.GetPinsAsync(repoId, profileId, profile.HeadRevision, CancellationToken.None);

        var revision = profile.CreateRevision(
            [Pin(versionId)],
            previous,
            _author,
            at ?? DateTimeOffset.UtcNow,
            label);

        dbContext.ProfileRevisions.Add(revision);

        await dbContext.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>The same write a restore makes: an old snapshot, copied to the front.</summary>
    private async Task GivenARestoreOf(RepoId repoId, ProfileId profileId, RevisionNumber source)
    {
        using var dbContext = fixture.CreateDbContext();

        var profile = (await dbContext.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!;
        var pins = await dbContext.ProfileRevisions.GetPinsAsync(repoId, profileId, source, CancellationToken.None);
        var previous = await dbContext.ProfileRevisions.GetPinsAsync(repoId, profileId, profile.HeadRevision, CancellationToken.None);

        var revision = profile.CreateRevision(
            pins,
            previous,
            _author,
            DateTimeOffset.UtcNow,
            origin: ProfileRevisionOrigin.Restored,
            sourceRevision: source);

        dbContext.ProfileRevisions.Add(revision);

        await dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private static ProfileModPin Pin(string versionId, bool locked = false) => new()
    {
        ModId = _modId,
        VersionId = new ModVersionId(versionId),
        Locked = locked
    };

    private static ModVersion CreateVersion(RepoId repoId, string versionId, int sequenceNumber) => new()
    {
        RepoId = repoId,
        ModId = _modId,
        Id = new ModVersionId(versionId),
        SequenceNumber = sequenceNumber,
        DisplayName = versionId,
        Description = "",
        FileName = $"{_modId.Value}.zip",
        ContentHash = TestHashes.Of(versionId),
        SizeBytes = 1024,
        Locked = false,
        Attributes = [],
        Created = _timestamp,
        Updated = _timestamp
    };
}
