using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Tags;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.EntityTypeConfigurations;
using ModsDude.Server.Persistence.Extensions;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;
using ModsDude.Server.Persistence.Tags;

namespace ModsDude.Server.Persistence.Tests;

[Collection(nameof(DatabaseCollection))]
public class TagAssignmentTests(DatabaseFixture fixture)
{
    private static readonly DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);


    [Fact]
    public async Task Two_users_cannot_share_a_tag_under_one_name_key()
    {
        var name = UniqueName();
        var tag = new FourDigitTag("1234");

        await SaveUserAsync(name, tag);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => SaveUserAsync(name.ToUpperInvariant(), tag));
        Assert.True(exception.IsUniqueViolation(UserConstraints.TagIndex));
    }

    [Fact]
    public async Task Two_repos_cannot_share_a_tag_under_one_name_key()
    {
        var name = UniqueName();
        var tag = new FourDigitTag("1234");

        await SaveRepoAsync(name, tag);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => SaveRepoAsync(name.ToUpperInvariant(), tag));
        Assert.True(exception.IsUniqueViolation(RepoConstraints.TagIndex));
    }

    [Fact]
    public async Task A_new_user_whose_tag_is_taken_gets_another()
    {
        var name = UniqueName();
        var taken = new FourDigitTag("1234");
        await SaveUserAsync(name, taken);

        using var dbContext = fixture.CreateDbContext();
        var user = NewUser(name);
        user.AssignTag(taken);
        dbContext.Users.Add(user);

        Assert.True(await dbContext.SaveWithFreeTagAsync(user, NullLogger.Instance, CancellationToken.None));
        Assert.NotEqual(taken, user.Tag);
    }

    [Fact]
    public async Task A_rename_keeps_the_tag_while_it_is_free_and_replaces_it_when_not()
    {
        var name = UniqueName();
        var tag = new FourDigitTag("4321");
        await SaveUserAsync(name, tag);
        var renamed = await SaveUserAsync(UniqueName(), tag);

        using (var dbContext = fixture.CreateDbContext())
        {
            var user = (await dbContext.Users.GetAsync(renamed, CancellationToken.None))!;
            user.Rename(new DisplayName(UniqueName()), _now);

            Assert.True(await dbContext.SaveWithFreeTagAsync(user, NullLogger.Instance, CancellationToken.None));
            Assert.Equal(tag, user.Tag);
        }

        using (var dbContext = fixture.CreateDbContext())
        {
            var user = (await dbContext.Users.GetAsync(renamed, CancellationToken.None))!;
            user.Rename(new DisplayName(name.ToLowerInvariant()), _now);

            Assert.True(await dbContext.SaveWithFreeTagAsync(user, NullLogger.Instance, CancellationToken.None));
            Assert.NotEqual(tag, user.Tag);
        }
    }

    [Fact]
    public async Task A_rename_that_only_changes_case_keeps_the_tag()
    {
        var name = UniqueName();
        var tag = new FourDigitTag("5678");
        var userId = await SaveUserAsync(name, tag);

        using var dbContext = fixture.CreateDbContext();
        var user = (await dbContext.Users.GetAsync(userId, CancellationToken.None))!;
        user.Rename(new DisplayName(name.ToUpperInvariant()), _now);

        Assert.True(await dbContext.SaveWithFreeTagAsync(user, NullLogger.Instance, CancellationToken.None));
        Assert.Equal(tag, user.Tag);
    }

    [Fact]
    public async Task Concurrent_sign_ups_with_one_name_and_one_starting_tag_end_with_different_tags()
    {
        var name = UniqueName();
        var start = new FourDigitTag("0042");

        var saves = Enumerable.Range(0, 4).Select(async _ =>
        {
            using var dbContext = fixture.CreateDbContext();
            var user = NewUser(name);
            user.AssignTag(start);
            dbContext.Users.Add(user);

            Assert.True(await dbContext.SaveWithFreeTagAsync(user, NullLogger.Instance, CancellationToken.None));

            return user.Tag;
        });

        var tags = await Task.WhenAll(saves);

        Assert.Equal(tags.Length, tags.Distinct().Count());
    }

    [Fact]
    public async Task A_repo_rename_onto_a_taken_tag_gets_another()
    {
        var name = UniqueName();
        var tag = new FourDigitTag("2468");
        await SaveRepoAsync(name, tag);
        var repoId = await SaveRepoAsync(UniqueName(), tag);

        using var dbContext = fixture.CreateDbContext();
        var repo = (await dbContext.Repos.GetAsync(repoId, CancellationToken.None))!;
        repo.Rename(new RepoName(name));

        Assert.True(await dbContext.SaveWithFreeTagAsync(repo, NullLogger.Instance, CancellationToken.None));
        Assert.NotEqual(tag, repo.Tag);
    }


    private static string UniqueName() => $"Name {Guid.NewGuid():N}"[..20];

    private static User NewUser(string name) => new(new UserId($"user-{Guid.NewGuid()}"), new DisplayName(name), _now);

    private async Task<UserId> SaveUserAsync(string name, FourDigitTag tag)
    {
        using var dbContext = fixture.CreateDbContext();
        var user = NewUser(name);
        user.AssignTag(tag);
        dbContext.Users.Add(user);
        await dbContext.SaveChangesAsync();

        return user.Id;
    }

    private async Task<RepoId> SaveRepoAsync(string name, FourDigitTag tag)
    {
        using var dbContext = fixture.CreateDbContext();
        var admin = TestTags.WithTestTag(new User(new UserId($"admin-{Guid.NewGuid()}"), new DisplayName("Admin"), _now));
        var repo = new Repo(new RepoName(name), _now, admin)
        {
            AdapterData = new AdapterData(new AdapterIdentifier("_test@1"), new AdapterConfiguration("{}"))
        };
        repo.AssignTag(tag);
        dbContext.Users.Add(admin);
        dbContext.Repos.Add(repo);
        await dbContext.SaveChangesAsync();

        return repo.Id;
    }
}
