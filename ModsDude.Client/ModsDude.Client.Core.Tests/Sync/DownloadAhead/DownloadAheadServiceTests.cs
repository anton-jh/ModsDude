using ModsDude.Client.Core.Concurrency;
using ModsDude.Client.Core.Sync;

namespace ModsDude.Client.Core.Tests.Sync.DownloadAhead;

public class DownloadAheadServiceTests
{
    [Fact]
    public async Task A_new_head_is_downloaded_into_the_store_in_the_background_and_reserved()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(1, "map", "map-1");
        fixture.Server.Pin(2, "map", "map-2");
        fixture.Server.Pin(2, "tractor", "tractor-1");

        fixture.Service.Start();
        fixture.MoveHead(2);

        await fixture.SettleAsync(() => fixture.Holds("map-2") && fixture.Holds("tractor-1") && fixture.Service.Progress.Count == 0);

        Assert.False(fixture.Holds("map-1"));
        Assert.All(fixture.Downloader.Opened, x => Assert.True(x.Background));
        Assert.Equal(
            new[] { SyncTestContent.HashOf("map-2"), SyncTestContent.HashOf("tractor-1") }.Order(StringComparer.Ordinal),
            fixture.Reserved.Order(StringComparer.Ordinal));

        await fixture.SettleAsync(() => fixture.Maintenance.Calls > 0);
    }

    [Fact]
    public async Task Only_what_the_mod_folder_lacks_is_downloaded()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.PutInFolder("map", "map-1");
        fixture.Server.Pin(2, "map", "map-1");
        fixture.Server.Pin(2, "tractor", "tractor-1");

        fixture.Service.Start();
        fixture.MoveHead(2);

        await fixture.SettleAsync(() => fixture.Holds("tractor-1") && fixture.Service.Progress.Count == 0);

        Assert.Equal([fixture.Link("tractor", "tractor-1")], fixture.Downloader.Opened.Select(x => x.Link));
        Assert.False(fixture.Holds("map-1"));
    }

    [Fact]
    public async Task Nothing_is_downloaded_for_a_folder_already_on_head()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(1, "map", "map-1");

        fixture.Service.Start();
        fixture.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(100);

        Assert.Empty(fixture.Downloader.Opened);
    }

    [Fact]
    public async Task Nothing_is_downloaded_while_turned_off_offline_or_metered()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(2, "map", "map-2");

        fixture.Settings.Update(x => x.DownloadAhead.Enabled = false);
        fixture.Connection.ReportUnreachable();
        fixture.Network.IsMetered = true;
        fixture.Service.Start();
        fixture.MoveHead(2);
        fixture.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(100);

        fixture.Settings.Update(x => x.DownloadAhead.Enabled = true);
        fixture.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(100);

        fixture.Connection.ReportReachable();
        fixture.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(100);

        Assert.Empty(fixture.Downloader.Opened);

        fixture.Network.IsMetered = false;

        await fixture.SettleAsync(() => fixture.Holds("map-2"));
    }

    [Fact]
    public async Task Turning_it_off_mid_download_stops_and_lets_go_of_the_reservations()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(2, "map", "map-2");
        fixture.Downloader.Hold(fixture.Link("map", "map-2"));

        fixture.Service.Start();
        fixture.MoveHead(2);
        await fixture.SettleAsync(() => fixture.Downloader.Opened.Count == 1);

        fixture.Settings.Update(x => x.DownloadAhead.Enabled = false);

        await fixture.SettleAsync(() => fixture.Service.Progress.Count == 0 && fixture.Reserved.Count == 0);
        fixture.Downloader.Release(fixture.Link("map", "map-2"));
        await Task.Delay(100);

        Assert.False(fixture.Holds("map-2"));
    }

    [Fact]
    public async Task A_head_that_moves_again_keeps_the_download_both_revisions_share()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(2, "map", "map-2");
        fixture.Server.Pin(2, "tractor", "tractor-old");
        fixture.Server.Pin(3, "map", "map-2");
        fixture.Server.Pin(3, "tractor", "tractor-new");
        fixture.Downloader.Hold(fixture.Link("map", "map-2"));
        fixture.Downloader.Hold(fixture.Link("tractor", "tractor-old"));

        fixture.Service.Start();
        fixture.MoveHead(2);
        await fixture.SettleAsync(() => fixture.Downloader.Opened.Count == 2);

        fixture.MoveHead(3);
        await fixture.SettleAsync(() => fixture.Holds("tractor-new"));

        fixture.Downloader.Release(fixture.Link("map", "map-2"));
        await fixture.SettleAsync(() => fixture.Holds("map-2"));

        Assert.Equal(1, fixture.Downloader.OpenedCount(fixture.Link("map", "map-2")));
        Assert.False(fixture.Holds("tractor-old"));
        Assert.DoesNotContain(SyncTestContent.HashOf("tractor-old"), fixture.Reserved);
    }

    [Fact]
    public async Task A_held_back_revision_waits_for_the_next_one()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(2, "map", "map-2");
        fixture.Server.Pin(3, "map", "map-3");
        fixture.Downloader.Hold(fixture.Link("map", "map-2"));

        fixture.Service.Start();
        fixture.MoveHead(2);
        await fixture.SettleAsync(() => fixture.Service.Progress.Count == 1);

        fixture.Service.HoldBack(fixture.Service.Progress[0].Key);
        await fixture.SettleAsync(() => fixture.Service.Progress.Count == 0);
        fixture.Downloader.Release(fixture.Link("map", "map-2"));
        fixture.Time.Advance(TimeSpan.FromMinutes(20));
        await Task.Delay(100);

        Assert.False(fixture.Holds("map-2"));

        fixture.MoveHead(3);
        await fixture.SettleAsync(() => fixture.Holds("map-3"));
    }

    [Fact]
    public async Task A_pinned_game_is_left_alone()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(2, "map", "map-2");
        fixture.Facts.Required = 1;

        fixture.Service.Start();
        fixture.MoveHead(2);
        fixture.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(100);

        Assert.Empty(fixture.Downloader.Opened);
    }

    [Fact]
    public async Task A_failed_file_is_counted_and_tried_again_later()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(2, "map", "map-2");
        fixture.Downloader.FailNext(fixture.Link("map", "map-2"));

        fixture.Service.Start();
        fixture.MoveHead(2);
        await fixture.SettleAsync(() => fixture.Service.FailedFiles == 1);

        Assert.False(fixture.Holds("map-2"));

        await fixture.SettleAsync(() => fixture.Holds("map-2") && fixture.Service.FailedFiles == 0, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_file_the_server_does_not_have_is_left_to_the_apply_and_not_counted()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(2, "map", "map-2");
        fixture.Server.Pin(2, "tractor", "tractor-1");
        fixture.Server.LoseFile("map");

        fixture.Service.Start();
        fixture.MoveHead(2);
        await fixture.SettleAsync(() => fixture.Holds("tractor-1") && fixture.Service.Progress.Count == 0);

        fixture.Time.Advance(TimeSpan.FromMinutes(20));
        await Task.Delay(100);

        Assert.Equal(0, fixture.Service.FailedFiles);
        Assert.False(fixture.Holds("map-2"));
    }

    [Fact]
    public async Task Store_maintenance_does_not_wait_for_it_and_it_carries_on_afterwards()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(2, "map", "map-2");
        fixture.Downloader.Hold(fixture.Link("map", "map-2"));

        fixture.Service.Start();
        fixture.MoveHead(2);
        await fixture.SettleAsync(() => fixture.Downloader.Opened.Count == 1);

        var exclusive = await fixture.Leases
            .AcquireExclusiveAsync(ResourceKeys.Store(fixture.Store), "verifying", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        exclusive.Dispose();
        fixture.Downloader.Release(fixture.Link("map", "map-2"));

        await fixture.SettleAsync(() => fixture.Holds("map-2"));
        Assert.Equal(2, fixture.Downloader.OpenedCount(fixture.Link("map", "map-2")));
    }

    [Fact]
    public async Task A_revision_that_does_not_fit_the_store_is_skipped_and_not_reserved()
    {
        using var fixture = new DownloadAheadFixture(storeLimit: 4);
        fixture.Server.Pin(2, "map", "map-2-is-too-big");

        fixture.Service.Start();
        fixture.MoveHead(2);
        fixture.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(200);

        Assert.Empty(fixture.Downloader.Opened);
        Assert.Empty(fixture.Reserved);
    }

    [Fact]
    public async Task A_revision_that_would_leave_the_disk_too_full_is_skipped()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(2, "map", "map-2");
        fixture.DiskSpace.Available = 1024L * 1024 * 1024;

        fixture.Service.Start();
        fixture.MoveHead(2);
        fixture.Time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(200);

        Assert.Empty(fixture.Downloader.Opened);
    }

    [Fact]
    public async Task An_apply_that_needs_a_blob_being_downloaded_ahead_joins_it()
    {
        using var fixture = new DownloadAheadFixture();
        fixture.Server.Pin(2, "map", "map-2");
        fixture.Downloader.Hold(fixture.Link("map", "map-2"));

        fixture.Service.Start();
        fixture.MoveHead(2);
        await fixture.SettleAsync(() => fixture.Downloader.Opened.Count == 1);

        var hash = SyncTestContent.HashOf("map-2");
        var apply = fixture.Gate.RunAsync(fixture.Store.RootPath, hash, background: false, _ => Task.CompletedTask, null, CancellationToken.None);

        fixture.Downloader.Release(fixture.Link("map", "map-2"));
        await apply.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(fixture.Holds("map-2"));
        Assert.Equal(1, fixture.Downloader.OpenedCount(fixture.Link("map", "map-2")));
    }
}
