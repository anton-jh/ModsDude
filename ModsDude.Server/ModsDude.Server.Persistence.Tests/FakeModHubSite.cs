using ModsDude.Server.Application.Dependencies;
using ModsDude.Server.Domain.ModHub;

namespace ModsDude.Server.Persistence.Tests;

/// <summary>
/// ModHub as a test scripts it: the same listing and mods for every game, except a game marked
/// unavailable. Every request is recorded.
/// </summary>
public class FakeModHubSite : IModHubSite
{
    /// <summary>The "latest" listing, page by page. Every page after these is past the end.</summary>
    public List<int[]> Pages { get; set; } = [];

    /// <summary>The version each mod's page shows. A mod not in here is one ModHub has no page for.</summary>
    public Dictionary<int, string> Versions { get; } = [];

    public HashSet<int> UnreadableMods { get; } = [];
    public HashSet<string> UnavailableGames { get; } = [];

    /// <summary>Thrown, once, when the mod is read.</summary>
    public Dictionary<int, Exception> FailingMods { get; } = [];

    /// <summary>Called as each mod is read, before anything else happens.</summary>
    public Action<int>? OnModRead { get; set; }

    public List<int> PagesRead { get; } = [];
    public List<int> ModsRead { get; } = [];


    /// <summary>Lists <paramref name="pages"/> and gives each mod on them a page at version 1.0.</summary>
    public void List(params int[][] pages)
    {
        Pages = [.. pages];

        foreach (var id in pages.SelectMany(x => x))
        {
            Versions.TryAdd(id, "1.0");
        }
    }

    public void ForgetRequests()
    {
        PagesRead.Clear();
        ModsRead.Clear();
    }

    public Task<ModHubListingPage> GetLatestPage(string game, int page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (UnavailableGames.Contains(game))
        {
            throw new ModHubUnavailableException($"{game} is unavailable.");
        }

        PagesRead.Add(page);

        return Task.FromResult(page < Pages.Count
            ? new ModHubListingPage(Pages[page], false)
            : new ModHubListingPage([], true));
    }

    public Task<ModHubModDetails?> GetMod(string game, int modHubId, CancellationToken cancellationToken)
    {
        OnModRead?.Invoke(modHubId);
        cancellationToken.ThrowIfCancellationRequested();
        ModsRead.Add(modHubId);

        if (FailingMods.Remove(modHubId, out var exception))
        {
            throw exception;
        }

        if (UnreadableMods.Contains(modHubId))
        {
            throw new ModHubUnreadableException($"Mod {modHubId} is unreadable.");
        }

        return Task.FromResult(Versions.TryGetValue(modHubId, out var version)
            ? new ModHubModDetails($"FS25_Mod{modHubId}.zip", $"Mod {modHubId}", null, version, null, null, null)
            : null);
    }
}
