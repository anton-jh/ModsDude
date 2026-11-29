using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.Extensions;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Persistence.Tests;

/// <summary>
/// What the delete endpoints ask the database before removing a version, and what the database does
/// if they were somehow not asked. Both are provider questions: the usage query reaches a mod
/// version through a profile's owned pin collection, and the refusal is a foreign key
/// declared Restrict rather than the cascade EF would otherwise infer.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public class ModVersionDeletionTests(DatabaseFixture fixture)
{
    private static readonly DateTimeOffset _timestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly ModId _modId = new("FS25_TestMod");
    private static readonly UserId _author = new("author");


    [Fact]
    public async Task A_version_a_profile_pins_is_reported_as_pinned()
    {
        var repoId = await GivenAModWithVersions("1.0.0", "2.0.0");
        await GivenAProfilePinning(repoId, "1.0.0");

        using var dbContext = fixture.CreateDbContext();

        Assert.True(await dbContext.ProfileRevisions.IsVersionPinnedAsync(repoId, _modId, new ModVersionId("1.0.0"), CancellationToken.None));
    }

    [Fact]
    public async Task A_version_no_profile_pins_is_not_reported_as_pinned()
    {
        var repoId = await GivenAModWithVersions("1.0.0", "2.0.0");
        await GivenAProfilePinning(repoId, "1.0.0");

        using var dbContext = fixture.CreateDbContext();

        Assert.False(await dbContext.ProfileRevisions.IsVersionPinnedAsync(repoId, _modId, new ModVersionId("2.0.0"), CancellationToken.None));
    }

    /// <summary>
    /// The consequence of keeping history: a version a profile has moved off is still pinned by the
    /// revision that pinned it, so in practice a version that has ever been used cannot be deleted.
    /// Reported so that the delete endpoint refuses it rather than the foreign key doing so behind
    /// the endpoint's back.
    /// </summary>
    [Fact]
    public async Task A_version_only_an_older_revision_pins_is_still_reported_as_pinned()
    {
        var repoId = await GivenAModWithVersions("1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, "1.0.0");

        await GivenTheProfileMovesTo(repoId, profileId, "2.0.0");

        using var dbContext = fixture.CreateDbContext();

        Assert.True(await dbContext.ProfileRevisions.IsVersionPinnedAsync(repoId, _modId, new ModVersionId("1.0.0"), CancellationToken.None));
    }

    [Fact]
    public async Task A_mod_is_reported_as_pinned_whichever_of_its_versions_is_pinned()
    {
        var repoId = await GivenAModWithVersions("1.0.0", "2.0.0");
        await GivenAProfilePinning(repoId, "2.0.0");

        using var dbContext = fixture.CreateDbContext();

        Assert.True(await dbContext.ProfileRevisions.IsModPinnedAsync(repoId, _modId, CancellationToken.None));
    }

    [Fact]
    public async Task A_mod_nothing_pins_is_not_reported_as_pinned()
    {
        var repoId = await GivenAModWithVersions("1.0.0");

        using var dbContext = fixture.CreateDbContext();

        Assert.False(await dbContext.ProfileRevisions.IsModPinnedAsync(repoId, _modId, CancellationToken.None));
    }

    /// <summary>
    /// The endpoints refuse this case themselves; the constraint is what stops a pin added
    /// between that check and the commit from being swept away without anyone asking.
    /// </summary>
    [Fact]
    public async Task Deleting_a_pinned_version_is_refused_by_the_database()
    {
        var repoId = await GivenAModWithVersions("1.0.0", "2.0.0");
        await GivenAProfilePinning(repoId, "1.0.0");

        using var dbContext = fixture.CreateDbContext();

        var version = await dbContext.ModVersions.GetAsync(repoId, _modId, new ModVersionId("1.0.0"), CancellationToken.None);
        dbContext.ModVersions.Remove(version!);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => dbContext.SaveChangesAsync(CancellationToken.None));

        // What the delete endpoints answer as "in use" when a pin lands between their check and the commit.
        Assert.True(exception.IsForeignKeyViolation());
        Assert.False(exception.IsUniqueViolation());
    }

    /// <summary>
    /// A pin holds only IDs, and its foreign key reuses the revision's repo column, so a version
    /// registered in another repo is no version at all as far as the database is concerned.
    /// </summary>
    [Fact]
    public async Task Pinning_a_version_from_another_repo_is_refused_by_the_database()
    {
        await GivenAModWithVersions("1.0.0");
        var repoId = await GivenAModWithVersions();

        using var dbContext = fixture.CreateDbContext();

        var profile = new Profile(repoId, new ProfileName($"profile-{Guid.NewGuid()}"), DateTimeOffset.UtcNow, new ProfileCreateRequestId(Guid.NewGuid()));

        dbContext.Profiles.Add(profile);
        dbContext.ProfileRevisions.Add(profile.CreateRevision(
            [new ProfileModPin { ModId = _modId, VersionId = new ModVersionId("1.0.0"), Locked = false }],
            [],
            _author,
            DateTimeOffset.UtcNow));

        await Assert.ThrowsAsync<DbUpdateException>(() => dbContext.SaveChangesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Deleting_an_unpinned_version_is_allowed()
    {
        var repoId = await GivenAModWithVersions("1.0.0", "2.0.0");
        await GivenAProfilePinning(repoId, "1.0.0");

        using (var dbContext = fixture.CreateDbContext())
        {
            var siblings = await dbContext.ModVersions.GetVersionsOfModAsync(repoId, _modId, CancellationToken.None);
            var removed = siblings.Single(x => x.Id == new ModVersionId("2.0.0"));

            dbContext.ModVersions.Remove(removed);
            ModVersionSequencer.CloseGap([.. siblings.Where(x => x != removed)], removed, _timestamp);

            await dbContext.SaveChangesAsync(CancellationToken.None);
        }

        using var verification = fixture.CreateDbContext();
        var remaining = await verification.ModVersions.GetVersionsOfModAsync(repoId, _modId, CancellationToken.None);

        Assert.Equal(["1.0.0"], remaining.Select(x => x.Id.Value));
    }


    private async Task<RepoId> GivenAModWithVersions(params string[] versionIds)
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

    private async Task<ProfileId> GivenAProfilePinning(RepoId repoId, string versionId)
    {
        using var dbContext = fixture.CreateDbContext();

        var profile = new Profile(repoId, new ProfileName($"profile-{Guid.NewGuid()}"), DateTimeOffset.UtcNow, new ProfileCreateRequestId(Guid.NewGuid()));

        var revision = profile.CreateRevision(
            [new ProfileModPin { ModId = _modId, VersionId = new ModVersionId(versionId), Locked = false }],
            [],
            _author,
            DateTimeOffset.UtcNow);

        dbContext.Profiles.Add(profile);
        dbContext.ProfileRevisions.Add(revision);

        await dbContext.SaveChangesAsync(CancellationToken.None);

        return profile.Id;
    }

    /// <summary>Saves a further revision of a profile that already exists.</summary>
    private async Task GivenTheProfileMovesTo(RepoId repoId, ProfileId profileId, string versionId)
    {
        using var dbContext = fixture.CreateDbContext();

        var profile = (await dbContext.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!;
        var previous = await dbContext.ProfileRevisions.GetPinsAsync(repoId, profileId, profile.HeadRevision, CancellationToken.None);

        var revision = profile.CreateRevision(
            [new ProfileModPin { ModId = _modId, VersionId = new ModVersionId(versionId), Locked = false }],
            previous,
            _author,
            DateTimeOffset.UtcNow);

        dbContext.ProfileRevisions.Add(revision);

        await dbContext.SaveChangesAsync(CancellationToken.None);
    }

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
