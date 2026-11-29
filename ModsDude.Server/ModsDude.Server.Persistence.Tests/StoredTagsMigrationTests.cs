using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using ModsDude.Server.Domain.Tags;
using ModsDude.Server.Persistence.DbContexts;
using Npgsql;
using System.Globalization;

namespace ModsDude.Server.Persistence.Tests;

/// <summary>
/// The fill that gave every existing user and repo its stored tag and name key. It is SQL over existing
/// rows, so it is tested by building rows before the columns existed and migrating across them.
/// </summary>
/// <remarks>
/// On a database of its own, outside the shared fixture, which is always migrated to the latest.
/// </remarks>
public class StoredTagsMigrationTests : IAsyncLifetime
{
    private const string _before = "20261125133252_BlobDeletionTriggersOnUpdate";
    private const string _target = "20261128181116_StoredTagsAndSignUpInvites";

    private static readonly DateTimeOffset _earlier = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _later = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);

    private string _connectionString = null!;
    private ServiceProvider _services = null!;


    public async Task InitializeAsync()
    {
        _connectionString = new NpgsqlConnectionStringBuilder(DatabaseFixture.ConnectionString)
        {
            Database = "modsdude-tests-stored-tags"
        }.ConnectionString;

        _services = new ServiceCollection()
            .AddDbContextFactory<ApplicationDbContext>(options => options.UseNpgsql(_connectionString))
            .BuildServiceProvider();

        using var dbContext = CreateDbContext();

        await dbContext.Database.EnsureDeletedAsync();
        await dbContext.GetService<IMigrator>().MigrateAsync(_before);
    }

    public async Task DisposeAsync()
    {
        using (var dbContext = CreateDbContext())
        {
            await dbContext.Database.EnsureDeletedAsync();
        }

        await _services.DisposeAsync();
    }


    [Fact]
    public async Task Users_get_their_derived_tag_and_the_later_of_a_colliding_pair_gets_a_free_one()
    {
        var (first, second) = FindCollidingSeeds(x => $"user-{x}");
        string[] others = ["auth0|5f7c8ec7c33c6c004bbafe82", "dev-user", "3f2504e0-4f89-11d3-9a0c-0305e82c3301"];

        await InsertUserAsync(second, "ANTON", _later);
        await InsertUserAsync(first, "Anton", _earlier);
        await InsertUserAsync(others[0], "Ｂertil", _earlier);
        await InsertUserAsync(others[1], "ﬁne", _earlier);
        await InsertUserAsync(others[2], "Öystein", _earlier);

        await MigrateAsync();

        var rows = await ReadAsync("""SELECT "Id", "NameKey", "Tag" FROM "Users";""");

        Assert.Equal(FourDigitTag.Derive(first).Value, rows[first].Tag);
        Assert.NotEqual(rows[first].Tag, rows[second].Tag);
        Assert.Equal("0000" == rows[first].Tag ? "0001" : "0000", rows[second].Tag);
        Assert.Equal(NameKey.For("Anton").Value, rows[first].NameKey);
        Assert.Equal(NameKey.For("ANTON").Value, rows[second].NameKey);

        foreach (var (id, name) in others.Zip(["Ｂertil", "ﬁne", "Öystein"]))
        {
            Assert.Equal(FourDigitTag.Derive(id).Value, rows[id].Tag);
            Assert.Equal(NameKey.For(name).Value, rows[id].NameKey);
        }
    }

    [Fact]
    public async Task Repos_get_the_tag_derived_from_their_id_text()
    {
        var (first, second) = FindCollidingSeeds(x => new Guid(x, 0, 0, new byte[8]).ToString("D", CultureInfo.InvariantCulture));
        var other = Guid.Parse("0b6e4c2a-8d1f-4e5b-9c3a-7f2d1e0a9b8c").ToString("D", CultureInfo.InvariantCulture);

        await InsertRepoAsync(first, "Vanilla", _earlier);
        await InsertRepoAsync(second, "vanilla", _later);
        await InsertRepoAsync(other, "Gården", _earlier);

        await MigrateAsync();

        var rows = await ReadAsync("""SELECT "Id"::text, "NameKey", "Tag" FROM "Repos";""");

        Assert.Equal(FourDigitTag.Derive(first).Value, rows[first].Tag);
        Assert.NotEqual(rows[first].Tag, rows[second].Tag);
        Assert.Equal(FourDigitTag.Derive(other).Value, rows[other].Tag);
        Assert.Equal(NameKey.For("Gården").Value, rows[other].NameKey);
    }


    /// <summary>The first two seeds, in order, whose derived tags are the same.</summary>
    private static (string First, string Second) FindCollidingSeeds(Func<int, string> seedFor)
    {
        var seen = new Dictionary<FourDigitTag, string>();

        for (var number = 0; ; number++)
        {
            var seed = seedFor(number);

            if (!seen.TryAdd(FourDigitTag.Derive(seed), seed))
            {
                return (seen[FourDigitTag.Derive(seed)], seed);
            }
        }
    }

    private async Task MigrateAsync()
    {
        using var dbContext = CreateDbContext();

        await dbContext.GetService<IMigrator>().MigrateAsync(_target);
    }

    private ApplicationDbContext CreateDbContext() => _services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

    private Task InsertUserAsync(string id, string name, DateTimeOffset created)
        => ExecuteAsync(
            """
            INSERT INTO "Users" ("Id", "DisplayName", "Created", "LastSeen", "ProfileLastUpdated", "IsTrusted", "TrustEpoch")
            VALUES (@id, @name, @created, @created, @created, false, 0);
            """,
            ("id", id), ("name", name), ("created", created));

    private Task InsertRepoAsync(string id, string name, DateTimeOffset created)
        => ExecuteAsync(
            """
            INSERT INTO "Repos" ("Id", "Name", "Created", "MembersVersion", "Version", "AdapterData_Id", "AdapterData_Configuration")
            VALUES (@id, @name, @created, 0, 0, '_test@1', '{}');
            """,
            ("id", Guid.Parse(id)), ("name", name), ("created", created));

    private async Task<Dictionary<string, (string NameKey, string Tag)>> ReadAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();

        var result = new Dictionary<string, (string, string)>();

        while (await reader.ReadAsync())
        {
            result[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2));
        }

        return result;
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand(sql, connection);

        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }
}
