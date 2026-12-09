namespace ModsDude.Client.Core.GameAdapters.Implementations.FarmingSimulatorV1;

/// <summary>
/// Paid DLCs are named like mods wherever the game refers to one, but install with the game rather
/// than into a mod folder, so ModsDude never manages them.
/// </summary>
internal static class FarmingSimulatorPaidDlc
{
    private const string _prefix = "pdlc_";


    public static bool IsPaidDlc(string name) => name.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase);
}
