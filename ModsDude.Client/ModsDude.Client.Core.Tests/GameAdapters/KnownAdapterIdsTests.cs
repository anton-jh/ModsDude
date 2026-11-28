using Microsoft.Extensions.DependencyInjection;
using ModsDude.Client.Core.GameAdapters;
using ModsDude.Server.Domain.Repos;

namespace ModsDude.Client.Core.Tests.GameAdapters;

/// <summary>
/// The server refuses a repo whose adapter ID isn't on its list, so the list has to name every adapter
/// this client has, older compatibility versions included, and nothing else.
/// </summary>
public class KnownAdapterIdsTests
{
    [Fact]
    public void The_server_knows_exactly_the_client_adapters()
    {
        using var services = new ServiceCollection()
            .AddGameAdapters(typeof(IGameAdapter).Assembly)
            .BuildServiceProvider();

        var clientIds = services.GetServices<IGameAdapter>()
            .Select(x => x.Id.ToString())
            .Order(StringComparer.Ordinal);

        var serverIds = KnownAdapters.All
            .Select(x => x.Value)
            .Order(StringComparer.Ordinal);

        Assert.Equal(serverIds, clientIds);
    }
}
