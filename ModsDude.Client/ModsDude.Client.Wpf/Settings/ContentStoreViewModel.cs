using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModsDude.Client.Core.Helpers;
using ModsDude.Client.Core.Sync;
using ModsDude.Client.Wpf.Shared;

namespace ModsDude.Client.Wpf.Settings;

/// <summary>One content store: where it lives, how large it may grow, and which disks it serves.</summary>
public partial class ContentStoreViewModel(
    string volumeRoot,
    string path,
    double maxSizeGigabytes,
    IFilePickerService filePickerService)
    : ObservableObject
{
    public event EventHandler? Modified;

    public string VolumeRoot { get; } = volumeRoot;

    [ObservableProperty]
    private string _path = path;

    /// <summary>The cap, in the units somebody types. The app keeps the store within it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsageSummary))]
    private double _maxSizeGigabytes = maxSizeGigabytes;

    private IReadOnlyList<string> _served = [];
    public IReadOnlyList<string> Served
    {
        get => _served;
        set
        {
            _served = value;
            OnPropertyChanged(nameof(Served));
            OnPropertyChanged(nameof(ServedSummary));
        }
    }

    /// <summary>
    /// A store with nothing to serve is listed rather than hidden. It is the one somebody is most
    /// likely to want emptied - a disk that used to hold a game and now holds only its cache.
    /// </summary>
    public string ServedSummary => Served.Count == 0
        ? "Serves no mod folders"
        : $"Serves {string.Join(", ", Served)}";

    /// <summary>What the store holds, once measured. Null while that is still being counted.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsageSummary))]
    private ContentStoreScan? _usage;

    /// <summary>What the store alone holds against its limit, in one line.</summary>
    public string UsageSummary => Usage switch
    {
        null => "Measuring…",
        { Entries.Count: 0 } => "Empty",
        _ => $"{ByteSize.Describe(Usage.OwnBytes)} of {ByteSize.Describe((long)(MaxSizeGigabytes * 1024 * 1024 * 1024))} · {ByteSize.Describe(Usage.SharedBytes)} shared with mod folders"
    };


    [RelayCommand]
    public void PickPath()
    {
        if (filePickerService.PickFolder(string.IsNullOrWhiteSpace(Path) ? null : Path) is string folder)
        {
            // A folder that already holds other things gets the store in a folder of its own inside
            // it: the store deletes files, and must never be pointed at somebody's Documents.
            Path = ContentStore.CanBeRootAt(folder)
                ? folder
                : System.IO.Path.Combine(folder, "ModsDude store");
        }
    }


    partial void OnPathChanged(string value)
    {
        Modified?.Invoke(this, EventArgs.Empty);
    }

    partial void OnMaxSizeGigabytesChanged(double value)
    {
        Modified?.Invoke(this, EventArgs.Empty);
    }
}
