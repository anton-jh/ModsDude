using Microsoft.Extensions.Logging.Abstractions;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Core.Sync.DownloadAhead;

namespace ModsDude.Client.Core.Tests.Sync.DownloadAhead;

public sealed class DownloadAheadFilesInPlaceTests : IDisposable
{
    private readonly TempDirectory _folder = new("download-ahead-in-place");
    private readonly DownloadAheadFilesInPlace _filesInPlace = new(NullLogger.Instance);


    public void Dispose() => _folder.Dispose();


    [Fact]
    public async Task A_file_as_the_apply_left_it_is_in_place_without_being_opened()
    {
        var entry = Recorded("map", "map-1");
        using var locked = new FileStream(_folder.Combine("map.zip"), FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Equal(Hashes("map-1"), await FindAsync([entry], Mod("map", "map-1")));
    }

    [Fact]
    public async Task A_mod_installed_in_the_game_is_in_place()
    {
        _folder.WriteFile("new.zip", "new-1");

        Assert.Equal(Hashes("new-1"), await FindAsync([], Mod("new", "new-1"), Mod("other", "other-1")));
    }

    [Fact]
    public async Task A_file_changed_since_the_apply_is_judged_by_its_bytes()
    {
        var entry = Recorded("map", "map-1");
        _folder.WriteFile("map.zip", "map-2");
        File.SetLastWriteTimeUtc(_folder.Combine("map.zip"), entry.ModifiedUtc.UtcDateTime.AddMinutes(1));

        Assert.Empty(await FindAsync([entry], Mod("map", "map-1")));
        Assert.Equal(Hashes("map-2"), await FindAsync([entry], Mod("map", "map-2")));
    }

    [Fact]
    public async Task A_suspect_file_is_judged_by_its_bytes()
    {
        var entry = Recorded("map", "map-1") with { ContentSuspect = true };

        Assert.Equal(Hashes("map-1"), await FindAsync([entry], Mod("map", "map-1")));

        _folder.WriteFile("map.zip", "map-x");

        Assert.Empty(await FindAsync([entry], Mod("map", "map-1")));
    }

    [Fact]
    public async Task A_recorded_file_that_is_gone_is_not_in_place()
    {
        var entry = Recorded("map", "map-1");
        File.Delete(_folder.Combine("map.zip"));

        Assert.Empty(await FindAsync([entry], Mod("map", "map-1")));
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_is_not_in_place_and_is_tried_again()
    {
        var path = _folder.WriteFile("new.zip", "new-1");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Empty(await FindAsync([], Mod("new", "new-1")));
        }

        Assert.Equal(Hashes("new-1"), await FindAsync([], Mod("new", "new-1")));
    }

    [Fact]
    public async Task In_a_shared_folder_only_what_was_applied_counts()
    {
        var entry = Recorded("map", "map-1");
        _folder.WriteFile("other.zip", "other-1");

        Assert.Equal(Hashes("map-1"), await FindAsync([entry], shared: true, Mod("map", "map-1"), Mod("other", "other-1")));
    }

    [Fact]
    public async Task A_folder_that_is_gone_is_an_error_rather_than_empty()
    {
        _folder.Dispose();

        await Assert.ThrowsAnyAsync<IOException>(() => FindAsync([], Mod("map", "map-1")));
    }


    private SyncManifestEntry Recorded(string modId, string content)
    {
        var file = new FileInfo(_folder.WriteFile($"{modId}.zip", content));

        return new SyncManifestEntry(modId, "1", SyncTestContent.HashOf(content), file.Name, file.Length, file.LastWriteTimeUtc);
    }

    private Task<IReadOnlyList<string>> FindAsync(SyncManifestEntry[] entries, params DesiredMod[] wanted)
        => FindAsync(entries, shared: false, wanted);

    private async Task<IReadOnlyList<string>> FindAsync(SyncManifestEntry[] entries, bool shared, params DesiredMod[] wanted)
    {
        var found = await _filesInPlace.FindAsync(
            new DownloadAheadFolder(_folder.Path, new SyncManifest
            {
                Target = Keys.Target(),
                RepoId = Guid.Empty,
                ProfileId = Guid.Empty,
                SyncedAt = DateTimeOffset.UnixEpoch,
                ModFolder = _folder.Path,
                Entries = entries,
                Shared = shared
            }),
            wanted,
            CancellationToken.None);

        return [.. found.Order(StringComparer.Ordinal)];
    }

    private static IEnumerable<string> Hashes(params string[] contents) => contents.Select(SyncTestContent.HashOf);

    private static DesiredMod Mod(string id, string content)
        => new(Keys.Mod(id), Keys.V("1"), SyncTestContent.HashOf(content), Locked: false) { SizeBytes = SyncTestContent.Bytes(content).Length };
}
