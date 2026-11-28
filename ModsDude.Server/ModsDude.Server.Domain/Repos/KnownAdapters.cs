namespace ModsDude.Server.Domain.Repos;

/// <summary>
/// Every game adapter ID the client of this build has, compatibility versions included. A repo can only
/// be created with one of these. A client test checks the list against the client's adapters.
/// </summary>
public static class KnownAdapters
{
    public static IReadOnlyList<AdapterIdentifier> All { get; } =
    [
        new("_beamng_drive@1"),
        new("_farming_simulator@1"),
    ];

    public static bool IsKnown(AdapterIdentifier id) => All.Contains(id);
}
