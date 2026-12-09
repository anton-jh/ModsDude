using CommunityToolkit.Mvvm.ComponentModel;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.Profiles.Editor;

namespace ModsDude.Client.Wpf.Profiles.Editor;

/// <summary>
/// A mod a savegame source lists that no source offers, shown after the left list's rows. It cannot
/// be picked, dragged or added; it shows what to look for.
/// </summary>
public sealed partial class MissingModRowViewModel(MissingModRow state) : ObservableObject
{
    public ModKey ModId { get; } = state.ModId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name))]
    [NotifyPropertyChangedFor(nameof(ModIdText))]
    [NotifyPropertyChangedFor(nameof(VersionText))]
    [NotifyPropertyChangedFor(nameof(HasVersion))]
    [NotifyPropertyChangedFor(nameof(Sources))]
    [NotifyPropertyChangedFor(nameof(HasSources))]
    [NotifyPropertyChangedFor(nameof(CopyTooltip))]
    private MissingModRow _state = state;

    public string Name => State.Name;

    public string ModIdText => State.ModId.Value;

    public string? VersionText => State.Version?.Value;

    public bool HasVersion => State.Version is not null;

    public string? Sources => State.Sources;

    public bool HasSources => State.Sources is not null;

    /// <summary>What the copy button puts on the clipboard: the title the save recorded, else the mod id.</summary>
    public string CopyText => State.Name;

    public string CopyTooltip => State.Title is null ? "Copy the mod id" : "Copy the title";
}
