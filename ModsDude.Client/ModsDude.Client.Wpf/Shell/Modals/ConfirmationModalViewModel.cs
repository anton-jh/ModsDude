using CommunityToolkit.Mvvm.Input;
using ModsDude.Client.Wpf.Shell.Sidebar;

namespace ModsDude.Client.Wpf.Shell.Modals;

public partial class ConfirmationModalViewModel(
    string title,
    string message,
    IconKind icon,
    string yesText = "Yes",
    string noText = "No",
    bool declineChangesNothing = true)
    : ModalViewModel
{
    public string Title { get; } = title;
    public string Message { get; } = message;
    public IconKind Icon { get; } = icon;
    public string YesText { get; } = yesText;
    public string NoText { get; } = noText;

    public bool Result { get; private set; }

    public override bool IsDismissable => declineChangesNothing;

    /// <summary>
    /// Whether this modal is telling rather than asking, and so has one button instead of two.
    /// </summary>
    /// <remarks>
    /// <b>Decided from the two answers being the same word, not from a flag the callers set.</b>
    /// <see cref="Refusal"/> and <see cref="Notice"/> are the two that reach here saying "OK" twice,
    /// and two identical buttons imply a choice that is not on offer - somebody reads them looking
    /// for the difference. Anything else that ends up with one word for both answers wants the same
    /// treatment for the same reason, which is why this is derived rather than declared.
    /// </remarks>
    public bool HasOneAnswer => string.Equals(YesText, NoText, StringComparison.Ordinal);


    [RelayCommand]
    public void SetYes()
    {
        Result = true;
        Done = true;
    }

    [RelayCommand]
    public void SetNo()
    {
        Result = false;
        Done = true;
    }

    /// <summary>
    /// Escape declines where declining changes nothing, including the destructive confirmations.
    /// Where "no" is itself an action, such as loading somebody else's save over your changes,
    /// only its button gives it.
    /// </summary>
    public override bool TryCancel()
    {
        if (declineChangesNothing is false)
        {
            return false;
        }

        SetNo();

        return true;
    }

    public override bool TryAccept()
    {
        SetYes();

        return true;
    }


    /// <summary>
    /// Putting something away, which is the only way a repo, profile or savegame ever goes away. It
    /// is reversible, so it asks far less insistently than a delete - the weight belongs on the
    /// permanent one, taken later from the archive.
    /// </summary>
    public static ConfirmationModalViewModel ConfirmArchive(string name, string what)
    {
        return new ConfirmationModalViewModel(
            $"Archive this {what}?",
            $"'{name}' moves to the Archive and its name becomes free to reuse.",
            IconKind.Question,
            "Archive",
            "Cancel");
    }

    public static ConfirmationModalViewModel ConfirmReloadChanged(string name)
    {
        return new ConfirmationModalViewModel(
            $"Reload '{name}'?",
            "Your unsaved changes are lost.",
            IconKind.Warning,
            "Reload",
            "Cancel");
    }

    public static ConfirmationModalViewModel ConfirmDiscardChanges()
    {
        return new ConfirmationModalViewModel(
            "Discard changes?",
            "Your unsaved changes are lost.",
            IconKind.Warning,
            "Discard",
            "Cancel");
    }

    /// <param name="stopsTracking">
    /// What happens to the savegames let go with the game, one sentence each. Empty where it holds none.
    /// </param>
    public static ConfirmationModalViewModel ConfirmDisconnectGame(string name, IReadOnlyList<string> stopsTracking)
    {
        return new ConfirmationModalViewModel(
            $"Disconnect {name}?",
            string.Join(" ", [$"ModsDude forgets where '{name}' is installed and which profile it follows. Nothing on disk changes.", .. stopsTracking]),
            stopsTracking.Count > 0 ? IconKind.Warning : IconKind.Question,
            "Disconnect",
            "Cancel");
    }

    /// <summary>
    /// The permanent one, reached from the archive. This is the modal that gets to be alarming.
    /// </summary>
    public static ConfirmationModalViewModel ConfirmDelete(string name)
    {
        return new ConfirmationModalViewModel(
            "Really?",
            $"'{name}' is deleted permanently.",
            IconKind.Warning,
            "Delete",
            "Cancel");
    }

    /// <summary>
    /// The permanent one for a repo, which takes the group's whole mod catalog, every profile with
    /// its history and every savegame with it. Separate from <see cref="ConfirmDelete"/> because
    /// that is a different order of loss from one profile or one savegame, and this modal is the
    /// last place anybody gets told.
    /// </summary>
    public static ConfirmationModalViewModel ConfirmDeleteRepo(string name)
    {
        return new ConfirmationModalViewModel(
            "Really?",
            $"'{name}' is deleted permanently, with every mod in it, every profile and its history, "
                + "and every savegame.",
            IconKind.Warning,
            "Delete",
            "Cancel");
    }

    public static ConfirmationModalViewModel ValidationErrors(List<string> validationErrors)
    {
        string message;

        if (validationErrors.Count > 5)
        {
            message = string.Join('\n', validationErrors[..4]) + "\n…";
        }
        else
        {
            message = string.Join('\n', validationErrors.Take(5));
        }

        return new ConfirmationModalViewModel(
            "Not so fast!",
            message,
            IconKind.Error,
            "OK",
            "OK");
    }

    /// <summary>
    /// Something that was refused, and why. Both buttons dismiss: the modal has two, and there is
    /// nothing here to decide, so making them differ would imply a choice that is not on offer.
    /// </summary>
    public static ConfirmationModalViewModel Refusal(string title, string message)
    {
        return new ConfirmationModalViewModel(title, message, IconKind.Warning, "OK", "OK");
    }

    /// <summary>
    /// What happened, once it has. The same shape as <see cref="Refusal"/> and deliberately not the
    /// same icon: reporting a finished piece of housekeeping under a warning teaches people that the
    /// warning means nothing.
    /// </summary>
    public static ConfirmationModalViewModel Notice(string title, string message)
    {
        return new ConfirmationModalViewModel(title, message, IconKind.None, "OK", "OK");
    }
}
