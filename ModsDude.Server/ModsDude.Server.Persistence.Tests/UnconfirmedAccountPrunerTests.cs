using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using ModsDude.Server.Application.Services;
using ModsDude.Server.Domain.Invites;
using ModsDude.Server.Domain.RepoMemberships;
using ModsDude.Server.Domain.Repos;
using ModsDude.Server.Domain.Users;
using ModsDude.Server.Persistence.Accounts;
using ModsDude.Server.Persistence.DbContexts;
using ModsDude.Server.Persistence.Extensions.EntityExtensions;
using Npgsql;

namespace ModsDude.Server.Persistence.Tests;

[Collection(nameof(DatabaseCollection))]
public class UnconfirmedAccountPrunerTests(DatabaseFixture fixture) : IAsyncLifetime
{
    private static readonly DateTime _now = new(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime _due = _now - UnconfirmedAccountPruner.ConfirmationPeriod - TimeSpan.FromHours(1);

    private readonly ConfirmBeforeSaving _confirmBeforeSaving = new();
    private ServiceProvider _services = null!;


    public Task InitializeAsync()
    {
        _services = new ServiceCollection()
            .AddLogging()
            .AddDbContext<ApplicationDbContext>(options => options
                .UseNpgsql(DatabaseFixture.ConnectionString)
                .AddInterceptors(_confirmBeforeSaving))
            .AddSingleton<ITimeService>(new FixedTime(_now))
            .AddScoped<IUnconfirmedAccountPruner, UnconfirmedAccountPruner>()
            .BuildServiceProvider();

        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();


    [Fact]
    public async Task A_due_sign_up_is_removed_and_its_codes_are_given_back()
    {
        var setup = await GivenASignUp(created: _due, confirmed: false, withTrustCode: true);

        await PruneAsync();

        using var dbContext = fixture.CreateDbContext();
        Assert.False(await dbContext.Users.AnyAsync(x => x.Id == setup.UserId));
        Assert.False(await dbContext.UserAccounts.AnyAsync(x => x.Id == setup.UserId.Value));

        var invite = await dbContext.RepoInvites.SingleAsync(x => x.Id == setup.InviteId);
        Assert.Equal(0, invite.Uses);

        var repo = (await dbContext.Repos.GetAsync(setup.RepoId, CancellationToken.None))!;
        Assert.False(repo.HasMember(setup.UserId));
        Assert.Equal(InviteStatus.Active, repo.GetInviteStatus(invite, _now));

        var trustCode = await dbContext.TrustCodes.SingleAsync(x => x.Id == setup.TrustCodeId);
        Assert.Null(trustCode.RedeemedBy);
        Assert.Equal(TrustCodeStatus.Active, trustCode.GetStatus(_now));
    }

    [Fact]
    public async Task A_sign_up_inside_the_confirmation_period_is_kept()
    {
        var setup = await GivenASignUp(created: _now - TimeSpan.FromDays(6), confirmed: false);

        await PruneAsync();

        await AssertKeptAsync(setup);
    }

    [Fact]
    public async Task A_confirmed_account_is_kept_however_old()
    {
        var setup = await GivenASignUp(created: _due.AddYears(-1), confirmed: true);

        await PruneAsync();

        await AssertKeptAsync(setup);
    }

    [Fact]
    public async Task A_confirmation_that_lands_first_wins()
    {
        var setup = await GivenASignUp(created: _due, confirmed: false, withTrustCode: true);
        _confirmBeforeSaving.AccountId = setup.UserId.Value;

        await PruneAsync();

        await AssertKeptAsync(setup);

        using var dbContext = fixture.CreateDbContext();
        Assert.Equal(setup.UserId, (await dbContext.TrustCodes.SingleAsync(x => x.Id == setup.TrustCodeId)).RedeemedBy);
    }

    [Fact]
    public async Task Running_again_gives_nothing_back_twice()
    {
        var setup = await GivenASignUp(created: _due, confirmed: false);

        await PruneAsync();
        await PruneAsync();

        using var dbContext = fixture.CreateDbContext();
        Assert.False(await dbContext.Users.AnyAsync(x => x.Id == setup.UserId));
        Assert.Equal(0, (await dbContext.RepoInvites.SingleAsync(x => x.Id == setup.InviteId)).Uses);
    }

    [Fact]
    public async Task Two_runs_at_once_remove_a_sign_up_once()
    {
        var setup = await GivenASignUp(created: _due, confirmed: false);

        await Task.WhenAll(PruneAsync(), PruneAsync());

        using var dbContext = fixture.CreateDbContext();
        Assert.False(await dbContext.Users.AnyAsync(x => x.Id == setup.UserId));
        Assert.Equal(0, (await dbContext.RepoInvites.SingleAsync(x => x.Id == setup.InviteId)).Uses);
    }

    [Fact]
    public async Task An_invite_that_expired_meanwhile_stays_expired()
    {
        var setup = await GivenASignUp(created: _due, confirmed: false, inviteExpiresAt: _due.AddDays(1));

        await PruneAsync();

        using var dbContext = fixture.CreateDbContext();
        var invite = await dbContext.RepoInvites.SingleAsync(x => x.Id == setup.InviteId);
        Assert.Equal(0, invite.Uses);
        Assert.Equal(InviteStatus.Expired, invite.GetOwnStatus(_now));
    }

    [Fact]
    public async Task A_sign_up_left_as_the_only_admin_is_kept()
    {
        var setup = await GivenASignUp(created: _due, confirmed: false);

        // Only reachable around the domain, which never makes an unconfirmed user an Admin.
        await ExecuteAsync(
            """UPDATE "RepoMemberships" SET "Level" = CASE WHEN "UserId" = @user THEN 'Admin' ELSE 'Member' END WHERE "RepoId" = @repo;""",
            ("user", setup.UserId.Value), ("repo", setup.RepoId.Value));

        await PruneAsync();

        await AssertKeptAsync(setup);
    }


    private async Task PruneAsync()
    {
        using var scope = _services.CreateScope();

        await scope.ServiceProvider.GetRequiredService<IUnconfirmedAccountPruner>().PruneAsync(CancellationToken.None);
    }

    private async Task AssertKeptAsync(SignUp setup)
    {
        using var dbContext = fixture.CreateDbContext();

        Assert.True(await dbContext.Users.AnyAsync(x => x.Id == setup.UserId));
        Assert.True(await dbContext.UserAccounts.AnyAsync(x => x.Id == setup.UserId.Value));
        Assert.True((await dbContext.Repos.GetAsync(setup.RepoId, CancellationToken.None))!.HasMember(setup.UserId));
        Assert.Equal(1, (await dbContext.RepoInvites.SingleAsync(x => x.Id == setup.InviteId)).Uses);
    }

    private async Task<SignUp> GivenASignUp(DateTime created, bool confirmed, bool withTrustCode = false, DateTime? inviteExpiresAt = null)
    {
        using var dbContext = fixture.CreateDbContext();

        var adminId = new UserId($"admin-{Guid.NewGuid()}");
        var admin = TestTags.WithTestTag(new User(adminId, new DisplayName("Admin"), created.AddDays(-1)));
        var repo = new Repo(new RepoName($"repo-{Guid.NewGuid()}"), created.AddDays(-1), admin)
        {
            AdapterData = new AdapterData(new AdapterIdentifier("_test@1"), new AdapterConfiguration("{}"))
        };
        var invite = new RepoInvite(
            repo.Id, InviteCodes.Generate(), new RepoInviteRequestId(Guid.NewGuid()), RepoMembershipLevel.Member,
            adminId, created.AddDays(-1), inviteExpiresAt ?? created.AddDays(30), maximumUses: 1);
        var trustCode = withTrustCode
            ? new TrustCode(InviteCodes.Generate(), new TrustCodeRequestId(Guid.NewGuid()), created.AddDays(-1), created.AddDays(30))
            : null;

        dbContext.Users.Add(admin);
        dbContext.Repos.Add(repo);
        dbContext.RepoInvites.Add(invite);
        if (trustCode is not null)
        {
            dbContext.TrustCodes.Add(trustCode);
        }

        var userId = new UserId(Guid.NewGuid().ToString());
        var user = TestTags.WithTestTag(UserSignUp.Create(userId, new DisplayName("Newcomer"), created, trustCode, [new RepoInviteRedemption(repo, invite)]));
        dbContext.Users.Add(user);

        var email = $"{Guid.NewGuid():N}@example.com";
        dbContext.UserAccounts.Add(new UserAccount
        {
            Id = userId.Value,
            UserName = userId.Value,
            NormalizedUserName = userId.Value.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = confirmed,
            SignUpRequestId = Guid.NewGuid(),
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });

        await dbContext.SaveChangesAsync();

        return new SignUp(userId, repo.Id, invite.Id, trustCode?.Id);
    }

    private static async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(DatabaseFixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand(sql, connection);

        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }


    private sealed record SignUp(UserId UserId, RepoId RepoId, RepoInviteId InviteId, TrustCodeId? TrustCodeId);

    private sealed class FixedTime(DateTime now) : ITimeService
    {
        public DateTime Now() => now;
    }

    /// <summary>
    /// Confirms the account's email on another connection just before the pruner saves, the way the
    /// confirmation page would if it landed between the pruner's read and its write.
    /// </summary>
    private sealed class ConfirmBeforeSaving : SaveChangesInterceptor
    {
        public string? AccountId { get; set; }


        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (AccountId is string accountId
                && eventData.Context!.ChangeTracker.Entries<UserAccount>().Any(x => x.Entity.Id == accountId && x.State == EntityState.Deleted))
            {
                await ExecuteAsync(
                    """UPDATE "UserAccounts" SET "EmailConfirmed" = true, "ConcurrencyStamp" = @stamp WHERE "Id" = @id;""",
                    ("stamp", Guid.NewGuid().ToString()), ("id", accountId));
            }

            return result;
        }
    }
}
