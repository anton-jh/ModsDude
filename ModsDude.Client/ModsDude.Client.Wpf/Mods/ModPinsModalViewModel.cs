using CommunityToolkit.Mvvm.Input;
using ModsDude.Client.Core.ModsDudeServer.Generated;
using ModsDude.Client.Wpf.Shell.Modals;
using System.Collections.ObjectModel;

namespace ModsDude.Client.Wpf.Mods;

/// <summary>
/// Why a mod could not be deleted, in terms of the profiles and revisions that are holding it - with
/// a way to go and look at each one, and to hide it instead.
/// </summary>
/// <remarks>
/// <para>
/// <b>Names and links every revision.</b> A repo has several profiles, each with hundreds of
/// revisions, and a version used once long ago is as undeletable as one used now, so each is
/// listed and linked as a next step.
/// </para>
/// <para>
/// <b>The head revision is called out separately.</b> Every other revision can be pruned; the head
/// cannot, because it is what the profile currently pins. Somebody has to take the mod out of the
/// profile and save before pruning is even the right tool, and that is a different job from tidying
/// up history.
/// </para>
/// </remarks>
public partial class ModPinsModalViewModel : ModalViewModel
{
    /// <param name="what">
    /// What was refused, named the way the user named it - "version 1.2.0 of Big Bud" rather than a
    /// pair of ids. The modal is about their action, not about the row it came from.
    /// </param>
    /// <param name="goToRevision">
    /// Opens a profile's history at one revision. Returns false where the shell refused - a page
    /// holding unsaved changes is entitled to say no - which is why the modal stays open until it
    /// knows the navigation happened.
    /// </param>
    public ModPinsModalViewModel(
        string what,
        ModPinsDto pins,
        Func<Guid, int, Task<bool>> goToRevision,
        bool canHide)
    {
        What = what;
        CanHide = canHide;
        Truncated = pins.Truncated;

        Profiles = [.. pins.Profiles.Select(x => new ProfilePinsViewModel(x, OnGoTo))];

        _goToRevision = goToRevision;
    }


    private readonly Func<Guid, int, Task<bool>> _goToRevision;


    public string What { get; }

    public ObservableCollection<ProfilePinsViewModel> Profiles { get; }

    public string Title => "Still in use";

    public string Message => Profiles.Count == 1
        ? $"{What} is used in 1 profile's history."
        : $"{What} is used in {Profiles.Count} profiles' histories.";

    /// <summary>
    /// What to actually do, said once rather than repeated per row. Two different jobs, and which
    /// one applies is decided by whether a head revision is in the list.
    /// </summary>
    public string Advice => Profiles.Any(x => x.IncludesHead)
        ? "Remove it from the current revision and save. Then an admin can prune the older revisions."
        : "An admin can prune these revisions to make it deletable.";

    public bool Truncated { get; }

    public string TruncationNote => "More not shown. Prune these to see the rest.";


    /// <summary>Whether hiding is offered: not where it is already hidden.</summary>
    public bool CanHide { get; }

    /// <summary>The user chose to hide it instead. Read once the modal has closed.</summary>
    public bool HideChosen { get; private set; }


    [RelayCommand]
    private void Close() => Done = true;

    [RelayCommand]
    private void Hide()
    {
        HideChosen = true;
        Done = true;
    }


    public override bool IsDismissable => true;

    /// <summary>Nothing to decide here, so both keys close it.</summary>
    public override bool TryCancel() => Press(CloseCommand);

    public override bool TryAccept() => Press(CloseCommand);


    private async void OnGoTo(Guid profileId, int revision)
    {
        // The modal has to be out of the way before the page it navigates to is on screen, and it
        // is closed regardless: a refused navigation leaves the user where they were, which is this
        // page, and reopening the modal over it would be the app arguing with itself.
        Done = true;

        await _goToRevision(profileId, revision);
    }
}


/// <summary>One profile's hold on the mod, and every revision of it that pins one.</summary>
public partial class ProfilePinsViewModel
{
    public ProfilePinsViewModel(ProfilePinsDto dto, Action<Guid, int> goTo)
    {
        ProfileId = dto.ProfileId;
        Name = dto.ProfileName;
        IncludesHead = dto.IncludesHead;

        Revisions = [.. dto.Revisions.Select(x => new RevisionLinkViewModel(dto.ProfileId, x, goTo))];
    }


    public Guid ProfileId { get; }
    public string Name { get; }

    /// <summary>
    /// Whether the profile's <em>current</em> revision is one of them. The one case pruning cannot
    /// solve, so the row says so rather than leaving somebody to compare numbers.
    /// </summary>
    public bool IncludesHead { get; }

    public ObservableCollection<RevisionLinkViewModel> Revisions { get; }

    public string Summary => Revisions.Count == 1
        ? "1 revision uses it"
        : $"{Revisions.Count} revisions use it";
}


/// <summary>One revision, as a link into the history page with it already selected.</summary>
public partial class RevisionLinkViewModel
{
    private readonly Guid _profileId;
    private readonly Action<Guid, int> _goTo;


    public RevisionLinkViewModel(Guid profileId, int revision, Action<Guid, int> goTo)
    {
        _profileId = profileId;
        _goTo = goTo;

        Revision = revision;
        Label = $"#{revision}";
    }


    public int Revision { get; }
    public string Label { get; }


    [RelayCommand]
    private void Open() => _goTo(_profileId, Revision);
}
