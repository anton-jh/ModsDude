using Microsoft.EntityFrameworkCore;
using ModsDude.Server.Domain.Profiles;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Savegames;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;

namespace ModsDude.Server.Persistence.Tests;

/// <summary>
/// The races the delete endpoints for savegames and profiles tell apart: a concurrent delete, which
/// is the outcome asked for, and a concurrent change, which the caller has to see first. Both reach
/// the endpoint as the same exception, so it reads the row again to know which one it was.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public class ArchivedDeletionConcurrencyTests(DatabaseFixture fixture)
{
    [Fact]
    public async Task Deleting_a_savegame_another_request_deleted_conflicts_and_finds_it_gone()
    {
        var (repoId, profileId) = await GivenARepoWithAProfile();
        var savegameId = await GivenAnArchivedSavegame(repoId, profileId);

        using var firstRequest = fixture.CreateDbContext();
        using var secondRequest = fixture.CreateDbContext();

        firstRequest.Savegames.Remove((await firstRequest.Savegames.GetAsync(repoId, savegameId, CancellationToken.None))!);
        secondRequest.Savegames.Remove((await secondRequest.Savegames.GetAsync(repoId, savegameId, CancellationToken.None))!);

        await firstRequest.SaveChangesAsync(CancellationToken.None);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => secondRequest.SaveChangesAsync(CancellationToken.None));

        secondRequest.ChangeTracker.Clear();

        Assert.False(await secondRequest.Savegames.AnyAsync(x => x.RepoId == repoId && x.Id == savegameId, CancellationToken.None));
    }

    [Fact]
    public async Task Deleting_a_savegame_another_request_restored_conflicts_and_keeps_it()
    {
        var (repoId, profileId) = await GivenARepoWithAProfile();
        var savegameId = await GivenAnArchivedSavegame(repoId, profileId);

        using var firstRequest = fixture.CreateDbContext();
        using var secondRequest = fixture.CreateDbContext();

        (await firstRequest.Savegames.GetAsync(repoId, savegameId, CancellationToken.None))!.Restore();
        secondRequest.Savegames.Remove((await secondRequest.Savegames.GetAsync(repoId, savegameId, CancellationToken.None))!);

        await firstRequest.SaveChangesAsync(CancellationToken.None);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => secondRequest.SaveChangesAsync(CancellationToken.None));

        secondRequest.ChangeTracker.Clear();

        Assert.True(await secondRequest.Savegames.AnyAsync(x => x.RepoId == repoId && x.Id == savegameId, CancellationToken.None));
    }

    [Fact]
    public async Task Deleting_a_profile_another_request_deleted_conflicts_and_finds_it_gone()
    {
        var (repoId, profileId) = await GivenARepoWithAProfile(archived: true);

        using var firstRequest = fixture.CreateDbContext();
        using var secondRequest = fixture.CreateDbContext();

        firstRequest.Profiles.Remove((await firstRequest.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!);
        secondRequest.Profiles.Remove((await secondRequest.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!);

        await firstRequest.SaveChangesAsync(CancellationToken.None);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => secondRequest.SaveChangesAsync(CancellationToken.None));

        secondRequest.ChangeTracker.Clear();

        Assert.False(await secondRequest.Profiles.AnyAsync(x => x.RepoId == repoId && x.Id == profileId, CancellationToken.None));
    }

    [Fact]
    public async Task Deleting_a_profile_another_request_restored_conflicts_and_keeps_it()
    {
        var (repoId, profileId) = await GivenARepoWithAProfile(archived: true);

        using var firstRequest = fixture.CreateDbContext();
        using var secondRequest = fixture.CreateDbContext();

        (await firstRequest.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!.Restore();
        secondRequest.Profiles.Remove((await secondRequest.Profiles.GetAsync(repoId, profileId, CancellationToken.None))!);

        await firstRequest.SaveChangesAsync(CancellationToken.None);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => secondRequest.SaveChangesAsync(CancellationToken.None));

        secondRequest.ChangeTracker.Clear();

        Assert.True(await secondRequest.Profiles.AnyAsync(x => x.RepoId == repoId && x.Id == profileId, CancellationToken.None));
    }


    private async Task<(RepoId RepoId, ProfileId ProfileId)> GivenARepoWithAProfile(bool archived = false)
    {
        using var dbContext = fixture.CreateDbContext();

        var userId = new UserId($"user-{Guid.NewGuid()}");
        var user = new User(userId, new DisplayName(userId.Value), DateTimeOffset.UtcNow);
        var repo = new Repo(new RepoName($"repo-{Guid.NewGuid()}"), DateTimeOffset.UtcNow, user)
        {
            AdapterData = new AdapterData(new AdapterIdentifier("_test@1"), new AdapterConfiguration("{}"))
        };

        var profile = new Profile(repo.Id, new ProfileName($"profile-{Guid.NewGuid()}"), DateTimeOffset.UtcNow, new ProfileCreateRequestId(Guid.NewGuid()));
        var revision = profile.CreateRevision([], [], userId, DateTimeOffset.UtcNow, origin: ProfileRevisionOrigin.Created);

        if (archived)
        {
            profile.Archive(DateTimeOffset.UtcNow);
        }

        dbContext.Users.Add(user);
        dbContext.Repos.Add(repo);
        dbContext.Profiles.Add(profile);
        dbContext.ProfileRevisions.Add(revision);

        await dbContext.SaveChangesAsync(CancellationToken.None);

        return (repo.Id, profile.Id);
    }

    private async Task<SavegameId> GivenAnArchivedSavegame(RepoId repoId, ProfileId profileId)
    {
        using var dbContext = fixture.CreateDbContext();

        var savegame = new Savegame(repoId, new SavegameName($"save-{Guid.NewGuid()}"), profileId, DateTimeOffset.UtcNow);
        savegame.Archive(DateTimeOffset.UtcNow);

        dbContext.Savegames.Add(savegame);

        await dbContext.SaveChangesAsync(CancellationToken.None);

        return savegame.Id;
    }
}
