using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using ModsDude.Server.Persistence.DbContexts;
using Npgsql;

namespace ModsDude.Server.Persistence.Tests;

/// <summary>
/// The attributes revision becomes the metadata revision, keeping every value, and every existing
/// version starts with no dependencies until the client backfill reads them.
/// </summary>
/// <remarks>
/// On a database of its own, outside the shared fixture, which is always migrated to the latest.
/// </remarks>
public class ModVersionDependenciesMigrationTests : IAsyncLifetime
{
    private const string _before = "20261129154207_DateTimeOffsetTimestamps";
    private const string _target = "20261208234146_ModVersionDependencies";

    private static readonly Guid _repoId = Guid.Parse("6c0f5d2e-3b1a-4f7e-9d8c-2a1b0e9f8d7c");
    private static readonly DateTimeOffset _created = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private string _connectionString = null!;
    private ServiceProvider _services = null!;


    public async Task InitializeAsync()
    {
        _connectionString = new NpgsqlConnectionStringBuilder(DatabaseFixture.ConnectionString)
        {
            Database = "modsdude-tests-mod-version-dependencies"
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
    public async Task An_existing_version_keeps_its_revision_and_attributes_and_has_no_dependencies()
    {
        await ExecuteAsync(
            """
            INSERT INTO "Repos" ("Id", "Name", "NameKey", "Tag", "Created", "MembersVersion", "Version", "AdapterData_Id", "AdapterData_Configuration")
            VALUES (@repo, 'Vanilla', 'vanilla', '0001', @created, 0, 0, '_test@1', '{}');

            INSERT INTO "ModVersions" ("RepoId", "ModId", "Id", "SequenceNumber", "DisplayName", "Description", "FileName", "ContentHash", "SizeBytes", "Locked", "AttributesRevision", "Created", "Updated")
            VALUES (@repo, 'fs25_tractor', '1.0.0', 0, 'Tractor', '', 'FS25_Tractor.zip', repeat('a', 64), 1024, false, 1, @created, @created);

            INSERT INTO "ModAttribute" ("ModVersionRepoId", "ModVersionModId", "ModVersionId", "Key", "Value")
            VALUES (@repo, 'fs25_tractor', '1.0.0', 'type', 'vehicle');
            """,
            ("repo", _repoId), ("created", _created));

        using (var dbContext = CreateDbContext())
        {
            await dbContext.GetService<IMigrator>().MigrateAsync(_target);
        }

        // Read with SQL rather than through the model, which carries columns later migrations add.
        using var reading = CreateDbContext();
        var revision = await reading.Database
            .SqlQuery<int>($"""SELECT "MetadataRevision" AS "Value" FROM "ModVersions" WHERE "RepoId" = {_repoId}""")
            .SingleAsync();
        var attributes = await reading.Database
            .SqlQuery<string>($"""SELECT "Key" || '=' || "Value" AS "Value" FROM "ModAttribute" WHERE "ModVersionRepoId" = {_repoId}""")
            .ToListAsync();
        var dependencies = await reading.Database
            .SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM "ModDependency" WHERE "ModVersionRepoId" = {_repoId}""")
            .SingleAsync();

        Assert.Equal(1, revision);
        Assert.Equal(["type=vehicle"], attributes);
        Assert.Equal(0, dependencies);
    }


    private ApplicationDbContext CreateDbContext() => _services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();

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
