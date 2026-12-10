using ModsDude.Client.Core.Mods;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using System.Reflection;

namespace ModsDude.Client.Core.Tests.Mods;

public class ModUsageListingTests
{
    private static readonly Guid _first = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid _second = Guid.Parse("00000000-0000-0000-0000-000000000002");


    [Fact]
    public async Task Every_page_is_read_and_positions_are_resolved_against_that_pages_profiles()
    {
        var client = UsageClient.Create(
            new GetModUsageResponse
            {
                Profiles = [_first, _second],
                Usage = [new ModUsageDto { ModId = "a", VersionId = "1", HeadProfiles = [1], PastProfileCount = 0 }],
                NextCursor = "page-2"
            },
            new GetModUsageResponse
            {
                Profiles = [_second],
                Usage = [new ModUsageDto { ModId = "b", VersionId = "1", HeadProfiles = [0], PastProfileCount = 3 }],
                NextCursor = null
            });

        var usage = await ModUsageListing.ReadAllAsync(client, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(
            [("a", _second, 0), ("b", _second, 3)],
            usage.Select(x => (x.ModId, Assert.Single(x.HeadProfileIds), x.PastProfileCount)));
        Assert.Equal([null, "page-2"], UsageClient.Cursors(client));
    }


    /// <summary>Answers only the usage listing, page by page.</summary>
    public class UsageClient : DispatchProxy
    {
        private readonly Queue<GetModUsageResponse> _pages = new();
        private readonly List<string?> _cursors = [];

        public static IModsClient Create(params GetModUsageResponse[] pages)
        {
            var client = Create<IModsClient, UsageClient>();
            var proxy = (UsageClient)(object)client;

            foreach (var page in pages)
            {
                proxy._pages.Enqueue(page);
            }

            return client;
        }

        public static IReadOnlyList<string?> Cursors(IModsClient client) => ((UsageClient)(object)client)._cursors;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IModsClient.GetModUsageV1Async))
            {
                throw new NotSupportedException(targetMethod?.Name);
            }

            _cursors.Add((string?)args![1]);

            return Task.FromResult(_pages.Dequeue());
        }
    }
}
