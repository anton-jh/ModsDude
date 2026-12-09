using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using ModsDude.Server.Persistence.DbContexts;
using Npgsql;

namespace ModsDude.Server.Persistence.Tests;

/// <summary>
/// The column that tells a version's attributes from an older adapter apart from ones that are current.
/// Every version that existed before it gets revision 0, which is what sends it to the client backfill.
/// </summary>
/// <remarks>
/// On a database of its own, outside the shared fixture, which is always migrated to the latest.
/// </remarks>
public class AttributesRevisionMigrationTests : IAsyncLifetime
{
    private const string _before = "20261128181116_StoredTagsAndSignUpInvites";
    private const string _target = "20261128234223_ModVersionAttributesRevision";

    private static readonly Guid _repoId = Guid.Parse("6c0f5d2e-3b1a-4f7e-9d8c-2a1b0e9f8d7c");
    private static readonly DateTimeOffset _created = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private string _connectionString = null!;
    private ServiceProvider _services = null!;


    public async Task InitializeAsync()
    {
        _connectionString = new NpgsqlConnectionStringBuilder(DatabaseFixture.ConnectionString)
        {
            Database = "modsdude-tests-attributes-revision"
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
    public async Task An_existing_version_gets_revision_0_and_keeps_its_attributes()
    {
        await ExecuteAsync(
            """
            INSERT INTO "Repos" ("Id", "Name", "NameKey", "Tag", "Created", "MembersVersion", "Version", "AdapterData_Id", "AdapterData_Configuration")
            VALUES (@repo, 'Vanilla', 'vanilla', '0001', @created, 0, 0, '_test@1', '{}');

            INSERT INTO "ModVersions" ("RepoId", "ModId", "Id", "SequenceNumber", "DisplayName", "Description", "FileName", "ContentHash", "SizeBytes", "Locked", "Created", "Updated")
            VALUES (@repo, 'fs25_tractor', '1.0.0', 0, 'Tractor', '', 'FS25_Tractor.zip', repeat('a', 64), 1024, false, @created, @created);

            INSERT INTO "ModAttribute" ("ModVersionRepoId", "ModVersionModId", "ModVersionId", "Key", "Value")
            VALUES (@repo, 'fs25_tractor', '1.0.0', 'type', 'vehicle');
            """,
            ("repo", _repoId), ("created", _created));

        using (var dbContext = CreateDbContext())
        {
            await dbContext.GetService<IMigrator>().MigrateAsync(_target);
        }

        // Read as columns rather than through the model, which describes the latest migration.
        using var reading = CreateDbContext();
        var revision = await reading.Database
            .SqlQuery<int>($"""SELECT "AttributesRevision" AS "Value" FROM "ModVersions" WHERE "RepoId" = {_repoId}""")
            .SingleAsync();
        var attributes = await reading.Database
            .SqlQuery<string>($"""SELECT "Key" || '=' || "Value" AS "Value" FROM "ModAttribute" WHERE "ModVersionRepoId" = {_repoId}""")
            .ToListAsync();

        Assert.Equal(0, revision);
        Assert.Equal(["type=vehicle"], attributes);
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
