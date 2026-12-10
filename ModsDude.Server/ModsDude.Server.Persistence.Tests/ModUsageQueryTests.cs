using ModsDude.Server.Domain.Mods;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.Extensions;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Persistence.Tests;

/// <summary>
/// The query behind the Manage page's "Unused" filter. A provider question rather than a model one:
/// it groups an owned collection reached through its owner, projects value-object keys out of the
/// group, and windows the result — none of which an in-memory substitute would answer for
/// PostgreSQL.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public class ModUsageQueryTests(DatabaseFixture fixture)
{
    private static readonly DateTimeOffset _timestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly UserId _author = new("author");


    [Fact]
    public async Task A_version_no_profile_pins_is_absent_rather_than_zero()
    {
        // Absence is the encoding, which is what keeps the response proportional to what is used
        // rather than to the size of the catalog.
        var repoId = await GivenARepoWithAMod("A", "1.0.0", "2.0.0");
        await GivenAProfilePinning(repoId, ("A", "1.0.0"));

        using var dbContext = fixture.CreateDbContext();

        var usage = (await dbContext.Database.GetModUsageAsync(repoId, null, 100, CancellationToken.None)).Items;

        Assert.Equal(["1.0.0"], usage.Select(x => x.VersionId.Value));
    }

    [Fact]
    public async Task Every_profile_pinning_a_version_at_its_head_is_listed_once_in_id_order()
    {
        var repoId = await GivenARepoWithAMod("A", "1.0.0");
        var first = await GivenAProfilePinning(repoId, ("A", "1.0.0"));
        var second = await GivenAProfilePinning(repoId, ("A", "1.0.0"));

        using var dbContext = fixture.CreateDbContext();

        var usage = (await dbContext.Database.GetModUsageAsync(repoId, null, 100, CancellationToken.None)).Items;

        Assert.Equal(new[] { first, second }.OrderBy(x => x.Value), Assert.Single(usage).HeadProfileIds);
    }

    [Fact]
    public async Task An_archived_profile_still_lists_its_head_pins()
    {
        var repoId = await GivenARepoWithAMod("A", "1.0.0");
        var profileId = await GivenAProfilePinning(repoId, ("A", "1.0.0"));

        using (var archiving = fixture.CreateDbContext())
        {
            var profile = (await archiving.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!;
            profile.Archive(DateTimeOffset.UtcNow);
            await archiving.SaveChangesAsync(CancellationToken.None);
        }

        using var dbContext = fixture.CreateDbContext();

        var usage = (await dbContext.Database.GetModUsageAsync(repoId, null, 100, CancellationToken.None)).Items;

        Assert.Equal([profileId], Assert.Single(usage).HeadProfileIds);
    }

    /// <summary>
    /// Otherwise a profile that has held a version across ten saves would read as ten profiles, and
    /// the Mods page's "used by" number would grow with the history rather than with the use. It is
    /// counted once on each side of the split it is on: here 1.0.0 is in the newest revision and in an
    /// older one, so it is one profile in each column - and 2.0.0 is only in an older one.
    /// </summary>
    [Fact]
    public async Task A_profile_that_pinned_a_version_in_several_revisions_is_still_counted_once()
    {
        var repoId = await GivenARepoWithAMod("A", "1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, ("A", "1.0.0"));

        await GivenAProfilePinning(repoId, profileId, ("A", "2.0.0"));
        await GivenAProfilePinning(repoId, profileId, ("A", "1.0.0"));

        using var dbContext = fixture.CreateDbContext();

        var usage = (await dbContext.Database.GetModUsageAsync(repoId, null, 100, CancellationToken.None)).Items;

        Assert.Equal(
            [("1.0.0", 1, 1), ("2.0.0", 0, 1)],
            usage.Select(x => (x.VersionId.Value, x.HeadProfileIds.Count, x.PastProfileCount)));
    }

    /// <summary>
    /// A version the profile has moved off is still pinned by the revision that pinned it, and the
    /// foreign key will not let it go - so reporting it as unused would offer a delete that is
    /// certain to be refused.
    /// </summary>
    [Fact]
    public async Task A_version_only_an_older_revision_pins_is_still_counted()
    {
        var repoId = await GivenARepoWithAMod("A", "1.0.0", "2.0.0");
        var profileId = await GivenAProfilePinning(repoId, ("A", "1.0.0"));

        await GivenAProfilePinning(repoId, profileId, ("A", "2.0.0"));

        using var dbContext = fixture.CreateDbContext();

        var usage = (await dbContext.Database.GetModUsageAsync(repoId, null, 100, CancellationToken.None)).Items;

        Assert.Equal(
            [("1.0.0", 0, 1), ("2.0.0", 1, 0)],
            usage.Select(x => (x.VersionId.Value, x.HeadProfileIds.Count, x.PastProfileCount)));
    }

    [Fact]
    public async Task Usage_is_scoped_to_the_repo_that_was_asked_about()
    {
        var repoId = await GivenARepoWithAMod("A", "1.0.0");
        var otherRepoId = await GivenARepoWithAMod("A", "1.0.0");

        await GivenAProfilePinning(otherRepoId, ("A", "1.0.0"));

        using var dbContext = fixture.CreateDbContext();

        Assert.Empty((await dbContext.Database.GetModUsageAsync(repoId, null, 100, CancellationToken.None)).Items);
    }

    [Fact]
    public async Task The_listing_is_read_by_keyset_and_says_whether_more_follow()
    {
        var repoId = await GivenARepoWithAMod("A", "1.0.0", "2.0.0");
        await GivenAMod(repoId, "B", "1.0.0");

        await GivenAProfilePinning(repoId, ("A", "1.0.0"), ("B", "1.0.0"));
        await GivenAProfilePinning(repoId, ("A", "2.0.0"));

        using var dbContext = fixture.CreateDbContext();

        var first = await dbContext.Database.GetModUsageAsync(repoId, null, 2, CancellationToken.None);
        var second = await dbContext.Database.GetModUsageAsync(repoId, Last(first), 2, CancellationToken.None);
        var whole = await dbContext.Database.GetModUsageAsync(repoId, null, 3, CancellationToken.None);

        Assert.Equal([("A", "1.0.0"), ("A", "2.0.0")], first.Items.Select(x => (x.ModId.Value, x.VersionId.Value)));
        Assert.True(first.HasMore);
        Assert.Equal([("B", "1.0.0")], second.Items.Select(x => (x.ModId.Value, x.VersionId.Value)));
        Assert.False(second.HasMore);
        Assert.Equal(3, whole.Items.Count);
        Assert.False(whole.HasMore);
    }

    /// <summary>
    /// A profile saved between two pages pins one version before the cursor and one after it. The
    /// next page picks up from the last row read, so it neither repeats that row nor skips the one
    /// after it, as an offset would.
    /// </summary>
    [Fact]
    public async Task A_version_pinned_between_pages_neither_repeats_nor_skips_a_row()
    {
        var repoId = await GivenARepoWithAMod("A", "1.0.0", "2.0.0");
        await GivenAMod(repoId, "B", "1.0.0", "2.0.0");
        await GivenAMod(repoId, "C", "1.0.0");

        await GivenAProfilePinning(repoId, ("A", "1.0.0"), ("B", "1.0.0"), ("C", "1.0.0"));

        using var dbContext = fixture.CreateDbContext();

        var first = await dbContext.Database.GetModUsageAsync(repoId, null, 2, CancellationToken.None);

        await GivenAProfilePinning(repoId, ("A", "2.0.0"), ("B", "2.0.0"));

        var second = await dbContext.Database.GetModUsageAsync(repoId, Last(first), 2, CancellationToken.None);

        Assert.Equal([("A", "1.0.0"), ("B", "1.0.0")], first.Items.Select(x => (x.ModId.Value, x.VersionId.Value)));
        Assert.Equal([("B", "2.0.0"), ("C", "1.0.0")], second.Items.Select(x => (x.ModId.Value, x.VersionId.Value)));
        Assert.False(second.HasMore);
    }


    private static (ModId, ModVersionId) Last(KeysetPage<ModVersionUsage> page)
        => (page.Items[^1].ModId, page.Items[^1].VersionId);


    private async Task<RepoId> GivenARepoWithAMod(string modId, params string[] versionIds)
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
        dbContext.ModVersions.AddRange(versionIds.Select((versionId, index) => CreateVersion(repo.Id, modId, versionId, index)));

        await dbContext.SaveChangesAsync(CancellationToken.None);

        return repo.Id;
    }

    private async Task GivenAMod(RepoId repoId, string modId, params string[] versionIds)
    {
        using var dbContext = fixture.CreateDbContext();

        dbContext.ModVersions.AddRange(versionIds.Select((versionId, index) => CreateVersion(repoId, modId, versionId, index)));

        await dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private Task<ProfileId> GivenAProfilePinning(RepoId repoId, params (string ModId, string VersionId)[] pinned)
        => GivenAProfilePinning(repoId, null, pinned);

    /// <summary>
    /// <paramref name="existing"/> saves another revision of a profile that is already there, which
    /// is what separates "two profiles pin this" from "one profile pinned it twice".
    /// </summary>
    private async Task<ProfileId> GivenAProfilePinning(RepoId repoId, ProfileId? existing, params (string ModId, string VersionId)[] pinned)
    {
        using var dbContext = fixture.CreateDbContext();

        var profile = existing is ProfileId profileId
            ? (await dbContext.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!
            : new Profile(repoId, new ProfileName($"profile-{Guid.NewGuid()}"), DateTimeOffset.UtcNow, new ProfileCreateRequestId(Guid.NewGuid()));

        var pins = pinned
            .Select(x => new ProfileModPin { ModId = new ModId(x.ModId), VersionId = new ModVersionId(x.VersionId), Locked = false })
            .ToList();

        var previous = existing is null
            ? []
            : await dbContext.ProfileRevisions.GetPinsAsync(repoId, profile.Id, profile.HeadRevision, CancellationToken.None);

        var revision = profile.CreateRevision(pins, previous, _author, DateTimeOffset.UtcNow);

        if (existing is null)
        {
            dbContext.Profiles.Add(profile);
        }

        dbContext.ProfileRevisions.Add(revision);

        await dbContext.SaveChangesAsync(CancellationToken.None);

        return profile.Id;
    }

    private static ModVersion CreateVersion(RepoId repoId, string modId, string versionId, int sequenceNumber) => new()
    {
        RepoId = repoId,
        ModId = new ModId(modId),
        Id = new ModVersionId(versionId),
        SequenceNumber = sequenceNumber,
        DisplayName = versionId,
        Description = "",
        FileName = $"{modId}.zip",
        ContentHash = TestHashes.Of(versionId),
        SizeBytes = 1024,
        Locked = false,
        Created = _timestamp,
        Updated = _timestamp
    };
}
