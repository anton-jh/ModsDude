using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Persistence.Tests;

/// <summary>
/// A profile's ignore list - the mods it ignores and the versions it dismisses - and the rules that keep
/// the ignored mods apart from what the profile pins. Provider questions: the sets are keyed by several
/// columns, the release is a query over a list of ids, and the cascade from a profile is the database's.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public class ProfileIgnoreListTests(DatabaseFixture fixture)
{
    private static readonly DateTimeOffset _timestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly UserId _author = new("author");
    private static readonly ModId _pinned = new("FS25_Pinned");
    private static readonly ModId _noise = new("FS25_Noise");
    private static readonly ModId _moreNoise = new("FS25_MoreNoise");
    private static readonly ModVersionId _v1 = new("1.0.0");
    private static readonly ModVersionId _v2 = new("2.0.0");


    [Fact]
    public async Task Ignoring_a_mod_the_repo_has_never_registered_is_allowed()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, _noise);

        Assert.Equal([_noise], await ReadIgnored(repoId, profileId));
    }

    /// <summary>The list is replaced, not added to: what the page showed is what is recorded.</summary>
    [Fact]
    public async Task Replacing_the_list_drops_what_it_no_longer_names()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, _noise, _moreNoise);
        await WhenReplacing(repoId, profileId, _moreNoise, new ModId("FS25_Other"));

        Assert.Equal(
            [_moreNoise, new ModId("FS25_Other")],
            (await ReadIgnored(repoId, profileId)).OrderBy(x => x.Value, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Writing_the_same_list_twice_changes_nothing()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, _noise, _moreNoise);
        await WhenReplacing(repoId, profileId, _noise, _moreNoise);

        Assert.Equal(2, (await ReadIgnored(repoId, profileId)).Count);
    }

    [Fact]
    public async Task Replacing_with_nothing_clears_the_list()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, _noise);
        await WhenReplacing(repoId, profileId);

        Assert.Empty(await ReadIgnored(repoId, profileId));
    }

    [Fact]
    public async Task Two_profiles_ignore_independently()
    {
        var (repoId, profileId) = await GivenAProfilePinning();
        var other = await GivenAnotherProfileInRepo(repoId);

        await WhenReplacing(repoId, profileId, _noise);

        Assert.Empty(await ReadIgnored(repoId, other));
    }

    [Fact]
    public async Task What_the_head_pins_is_found_when_it_is_asked_to_be_ignored()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        using var dbContext = fixture.CreateDbContext();

        var profile = (await dbContext.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!;
        var overlap = await dbContext.FindPinnedAsync(profile, [_pinned, _noise], CancellationToken.None);

        Assert.Equal([_pinned], overlap);
    }

    /// <summary>
    /// Only the head counts. A mod an older revision pinned is exactly the sort of thing somebody
    /// wants to ignore, so it must not be refused for having once been in the profile.
    /// </summary>
    [Fact]
    public async Task A_mod_only_an_older_revision_pinned_may_be_ignored()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        await GivenARevisionPinning(repoId, profileId, _noise);

        using var dbContext = fixture.CreateDbContext();

        var profile = (await dbContext.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!;

        Assert.Empty(await dbContext.FindPinnedAsync(profile, [_pinned], CancellationToken.None));
    }

    /// <summary>
    /// The other half of the rule. A save writes a revision without mentioning the ignore list, and
    /// what it newly pins has to stop being ignored - or a mod ignored yesterday and pinned today
    /// would be both.
    /// </summary>
    [Fact]
    public async Task Pinning_an_ignored_mod_in_a_revision_stops_ignoring_it()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, _noise, _moreNoise);
        await GivenARevisionPinning(repoId, profileId, _pinned, _noise);

        Assert.Equal([_moreNoise], await ReadIgnored(repoId, profileId));
    }

    /// <summary>
    /// A mod that is removed and imported again must not come back hidden, in any profile of the repo
    /// - and another repo's mod of the same id is not this one.
    /// </summary>
    [Fact]
    public async Task Removing_a_mod_takes_it_off_every_ignore_list_in_the_repo()
    {
        var (repoId, profileId) = await GivenAProfilePinning();
        var other = await GivenAnotherProfileInRepo(repoId);
        var (elsewhere, elsewhereProfile) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, _noise, _moreNoise);
        await WhenReplacing(repoId, other, _noise);
        await WhenReplacing(elsewhere, elsewhereProfile, _noise);

        using (var dbContext = fixture.CreateDbContext())
        {
            await dbContext.ReleaseModAsync(repoId, _noise, CancellationToken.None);
            await dbContext.SaveChangesAsync(CancellationToken.None);
        }

        Assert.Equal([_moreNoise], await ReadIgnored(repoId, profileId));
        Assert.Empty(await ReadIgnored(repoId, other));
        Assert.Equal([_noise], await ReadIgnored(elsewhere, elsewhereProfile));
    }

    [Fact]
    public async Task Dismissed_versions_are_replaced_with_the_list_and_kept_apart_from_the_ignored_mods()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, [_noise], [new(_pinned, _v1), new(_pinned, _v2), new(_noise, _v2)]);
        await WhenReplacing(repoId, profileId, [], [new(_pinned, _v2), new(_moreNoise, _v1)]);

        var list = await ReadList(repoId, profileId);

        Assert.Empty(list.Mods);
        Assert.True(list.Versions.SetEquals([new DismissedVersion(_pinned, _v2), new DismissedVersion(_moreNoise, _v1)]));
    }

    [Fact]
    public async Task Writing_the_same_dismissals_twice_changes_nothing()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, [], [new(_pinned, _v1), new(_pinned, _v2)]);
        await WhenReplacing(repoId, profileId, [], [new(_pinned, _v1), new(_pinned, _v2)]);

        Assert.Equal(2, (await ReadList(repoId, profileId)).Versions.Count);
    }

    /// <summary>The version a client sends back is a concurrency token: a write against a stale one is refused.</summary>
    [Fact]
    public async Task Replacing_the_list_against_a_stale_version_is_refused()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        using var first = fixture.CreateDbContext();
        using var second = fixture.CreateDbContext();

        var firstProfile = (await first.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!;
        var secondProfile = (await second.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!;

        await first.ReplaceIgnoreListAsync(firstProfile, List([], [new(_pinned, _v1)]), CancellationToken.None);
        firstProfile.NoteIgnoredReplaced();
        await first.SaveChangesAsync(CancellationToken.None);

        await second.ReplaceIgnoreListAsync(secondProfile, List([], [new(_pinned, _v2)]), CancellationToken.None);
        secondProfile.NoteIgnoredReplaced();

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(CancellationToken.None));
        Assert.True((await ReadList(repoId, profileId)).Versions.SetEquals([new DismissedVersion(_pinned, _v1)]));
    }

    /// <summary>Dismissals hold for pinned mods too, so writing a revision leaves them alone.</summary>
    [Fact]
    public async Task Pinning_a_mod_keeps_its_dismissed_versions()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, [], [new(_noise, _v2)]);
        await GivenARevisionPinning(repoId, profileId, _pinned, _noise);

        Assert.True((await ReadList(repoId, profileId)).Versions.SetEquals([new DismissedVersion(_noise, _v2)]));
    }

    [Fact]
    public async Task Removing_a_mod_takes_its_dismissed_versions_off_every_list_in_the_repo()
    {
        var (repoId, profileId) = await GivenAProfilePinning();
        var other = await GivenAnotherProfileInRepo(repoId);
        var (elsewhere, elsewhereProfile) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, [], [new(_noise, _v1), new(_noise, _v2), new(_pinned, _v2)]);
        await WhenReplacing(repoId, other, [], [new(_noise, _v2)]);
        await WhenReplacing(elsewhere, elsewhereProfile, [], [new(_noise, _v2)]);

        using (var dbContext = fixture.CreateDbContext())
        {
            await dbContext.ReleaseModAsync(repoId, _noise, CancellationToken.None);
            await dbContext.SaveChangesAsync(CancellationToken.None);
        }

        Assert.True((await ReadList(repoId, profileId)).Versions.SetEquals([new DismissedVersion(_pinned, _v2)]));
        Assert.Empty((await ReadList(repoId, other)).Versions);
        Assert.Single((await ReadList(elsewhere, elsewhereProfile)).Versions);
    }

    [Fact]
    public async Task Removing_a_version_takes_only_that_version_off_every_list_in_the_repo()
    {
        var (repoId, profileId) = await GivenAProfilePinning();
        var other = await GivenAnotherProfileInRepo(repoId);
        var (elsewhere, elsewhereProfile) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, [_noise], [new(_noise, _v1), new(_noise, _v2)]);
        await WhenReplacing(repoId, other, [], [new(_noise, _v2)]);
        await WhenReplacing(elsewhere, elsewhereProfile, [], [new(_noise, _v2)]);

        using (var dbContext = fixture.CreateDbContext())
        {
            await dbContext.ReleaseModVersionAsync(repoId, _noise, _v2, CancellationToken.None);
            await dbContext.SaveChangesAsync(CancellationToken.None);
        }

        var list = await ReadList(repoId, profileId);

        Assert.Equal([_noise], list.Mods);
        Assert.True(list.Versions.SetEquals([new DismissedVersion(_noise, _v1)]));
        Assert.Empty((await ReadList(repoId, other)).Versions);
        Assert.Single((await ReadList(elsewhere, elsewhereProfile)).Versions);
    }

    [Fact]
    public async Task Deleting_a_profile_takes_what_it_ignored()
    {
        var (repoId, profileId) = await GivenAProfilePinning();

        await WhenReplacing(repoId, profileId, [_noise], [new(_noise, _v2)]);

        using (var dbContext = fixture.CreateDbContext())
        {
            await dbContext.ProfileRevisions.Where(x => x.RepoId == repoId && x.ProfileId == profileId).ExecuteDeleteAsync();
            await dbContext.Profiles.Where(x => x.RepoId == repoId && x.Id == profileId).ExecuteDeleteAsync();
        }

        using var verification = fixture.CreateDbContext();

        Assert.Equal(0, await verification.ProfileIgnoredMods.CountAsync(x => x.RepoId == repoId));
        Assert.Equal(0, await verification.ProfileDismissedVersions.CountAsync(x => x.RepoId == repoId));
    }


    private Task WhenReplacing(RepoId repoId, ProfileId profileId, params ModId[] modIds)
        => WhenReplacing(repoId, profileId, modIds, []);

    private async Task WhenReplacing(RepoId repoId, ProfileId profileId, ModId[] modIds, DismissedVersion[] versions)
    {
        using var dbContext = fixture.CreateDbContext();

        var profile = (await dbContext.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!;

        await dbContext.ReplaceIgnoreListAsync(profile, List(modIds, versions), CancellationToken.None);

        await dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<IReadOnlySet<ModId>> ReadIgnored(RepoId repoId, ProfileId profileId)
        => (await ReadList(repoId, profileId)).Mods;

    private async Task<ProfileIgnoreList> ReadList(RepoId repoId, ProfileId profileId)
    {
        using var dbContext = fixture.CreateDbContext();

        return await dbContext.GetIgnoreListAsync(repoId, profileId, CancellationToken.None);
    }

    private static ProfileIgnoreList List(ModId[] modIds, DismissedVersion[] versions) => new(modIds.ToHashSet(), versions.ToHashSet());

    private async Task<(RepoId RepoId, ProfileId ProfileId)> GivenAProfilePinning()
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
        var pinnedVersion = CreateVersion(repo.Id, _pinned);

        dbContext.ModVersions.AddRange(pinnedVersion, CreateVersion(repo.Id, _noise));

        var profile = new Profile(repo.Id, new ProfileName($"profile-{Guid.NewGuid()}"), DateTimeOffset.UtcNow, new ProfileCreateRequestId(Guid.NewGuid()));

        dbContext.Profiles.Add(profile);
        dbContext.ProfileRevisions.Add(profile.CreateRevision(
            [new ProfileModPin { ModId = pinnedVersion.ModId, VersionId = pinnedVersion.Id, Locked = false }],
            [],
            _author,
            DateTimeOffset.UtcNow,
            origin: ProfileRevisionOrigin.Created));

        await dbContext.SaveChangesAsync(CancellationToken.None);

        return (repo.Id, profile.Id);
    }

    private async Task<ProfileId> GivenAnotherProfileInRepo(RepoId repoId)
    {
        using var dbContext = fixture.CreateDbContext();

        var profile = new Profile(repoId, new ProfileName($"profile-{Guid.NewGuid()}"), DateTimeOffset.UtcNow, new ProfileCreateRequestId(Guid.NewGuid()));

        dbContext.Profiles.Add(profile);
        dbContext.ProfileRevisions.Add(profile.CreateRevision([], [], _author, DateTimeOffset.UtcNow, origin: ProfileRevisionOrigin.Created));

        await dbContext.SaveChangesAsync(CancellationToken.None);

        return profile.Id;
    }

    /// <summary>The write a save makes: the new revision, and the release of whatever it pins.</summary>
    private async Task GivenARevisionPinning(RepoId repoId, ProfileId profileId, params ModId[] modIds)
    {
        using var dbContext = fixture.CreateDbContext();

        var profile = (await dbContext.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!;
        var previous = await dbContext.ProfileRevisions.GetPinsAsync(repoId, profileId, profile.HeadRevision, CancellationToken.None);

        var pins = modIds
            .Select(x => new ProfileModPin { ModId = x, VersionId = new ModVersionId("1.0.0"), Locked = false })
            .ToList();

        var revision = profile.CreateRevision(pins, previous, _author, DateTimeOffset.UtcNow);

        dbContext.ProfileRevisions.Add(revision);
        await dbContext.ReleasePinnedAsync(profile, pins, CancellationToken.None);

        await dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private static ModVersion CreateVersion(RepoId repoId, ModId modId) => new()
    {
        RepoId = repoId,
        ModId = modId,
        Id = new ModVersionId("1.0.0"),
        SequenceNumber = 0,
        DisplayName = modId.Value,
        Description = "",
        FileName = $"{modId.Value}.zip",
        ContentHash = TestHashes.Of(modId.Value),
        SizeBytes = 1024,
        Locked = false,
        Attributes = [],
        Created = _timestamp,
        Updated = _timestamp
    };
}
