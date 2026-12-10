using CommunityToolkit.Mvvm.ComponentModel;

namespace ModsDude.Client.Wpf.Settings;

/// <summary>
/// One disk holding mod folders, and the choice of which store serves it.
/// </summary>
public partial class VolumeAssignmentViewModel : ObservableObject
{
    public VolumeAssignmentViewModel(
        string volumeRoot,
        int modFolderCount,
        string servingVolume,
        IReadOnlyList<string> candidateVolumes)
    {
        VolumeRoot = volumeRoot;
        ModFolderCount = modFolderCount;
        Options = candidateVolumes
            .Select(x => new ServingVolumeOption(x, DescribeOption(volumeRoot, x)))
            .ToList();
        _servingVolume = Options.Any(x => string.Equals(x.VolumeRoot, servingVolume, StringComparison.OrdinalIgnoreCase))
            ? servingVolume
            : volumeRoot;
    }


    public event EventHandler? ServingVolumeChanged;

    public string VolumeRoot { get; }
    public int ModFolderCount { get; }
    public IReadOnlyList<ServingVolumeOption> Options { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TradeOff))]
    [NotifyPropertyChangedFor(nameof(IsServedByOwnStore))]
    private string _servingVolume;

    public string ModFolderSummary => ModFolderCount == 1
        ? "1 mod folder"
        : $"{ModFolderCount} mod folders";

    /// <summary>
    /// Both sides of the choice, in the same words either way. A store on another disk is a
    /// deliberate trade of sync time for space, not a misconfiguration.
    /// </summary>
    public string TradeOff => IsServedByOwnStore
        ? "No extra space · fast sync"
        : "Less space used on this disk · slower sync";

    public bool IsServedByOwnStore => string.Equals(ServingVolume, VolumeRoot, StringComparison.OrdinalIgnoreCase);


    partial void OnServingVolumeChanged(string value)
    {
        ServingVolumeChanged?.Invoke(this, EventArgs.Empty);
    }


    private static string DescribeOption(string volumeRoot, string candidate)
    {
        return string.Equals(volumeRoot, candidate, StringComparison.OrdinalIgnoreCase)
            ? $"Own store on {candidate}"
            : $"Store on {candidate}";
    }
}

public record ServingVolumeOption(string VolumeRoot, string Description);
