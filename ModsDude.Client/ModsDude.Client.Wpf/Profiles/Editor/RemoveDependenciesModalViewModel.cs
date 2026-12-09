using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModsDude.Client.Core.Models;
using ModsDude.Client.Core.Profiles.Editor;
using ModsDude.Client.Wpf.Shell.Modals;

namespace ModsDude.Client.Wpf.Profiles.Editor;

/// <summary>
/// The dependencies that could go with mods just removed, nested under the mods that need them, with
/// a box each. Every box starts checked; what the user unchecks is all the state there is.
/// </summary>
public partial class RemoveDependenciesModalViewModel : ModalViewModel
{
    public RemoveDependenciesModalViewModel(DependencyRemovalPlan plan, Func<ModKey, string> nameOf)
    {
        _selection = new DependencyRemovalSelection(plan);

        var rows = new List<RemoveDependencyRowViewModel>();

        foreach (var root in plan.Roots)
        {
            rows.Add(new RemoveDependencyRowViewModel(nameOf(root.ModId), 0, null, Toggle));
            Flatten(root.Children, 1);
        }

        void Flatten(IReadOnlyList<DependencyRemovalNode> nodes, int depth)
        {
            foreach (var node in nodes)
            {
                rows.Add(new RemoveDependencyRowViewModel(nameOf(node.ModId), depth, node, Toggle));
                Flatten(node.Children, depth + 1);
            }
        }

        Rows = rows;
        Show(_selection);
    }


    public IReadOnlyList<RemoveDependencyRowViewModel> Rows { get; }

    public string Title => "Remove dependencies";

    public string Message => "Not needed by anything else in this profile.";

    /// <summary>Empty until something is confirmed, so a dismissed modal removes nothing.</summary>
    public IReadOnlyList<ModKey> Result { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfirmText))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private DependencyRemovalSelection _selection;

    public string ConfirmText => Selection.ToRemove.Count switch
    {
        0 => "Remove",
        1 => "Remove 1 mod",
        var count => $"Remove {count} mods"
    };


    private bool CanConfirm() => Selection.ToRemove.Count > 0;

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm()
    {
        Result = Selection.ToRemove;
        Done = true;
    }

    [RelayCommand]
    private void Cancel()
    {
        Done = true;
    }


    public override bool IsDismissable => true;

    public override bool TryCancel() => Press(CancelCommand);

    public override bool TryAccept() => Press(ConfirmCommand);


    partial void OnSelectionChanged(DependencyRemovalSelection value) => Show(value);

    private void Toggle(DependencyRemovalNode node) => Selection = Selection.Toggle(node);

    private void Show(DependencyRemovalSelection selection)
    {
        foreach (var row in Rows)
        {
            row.Show(selection);
        }
    }
}

/// <summary>
/// A removed mod, shown as a heading, or a dependency with a box: checked to remove it, in between
/// where something under it stays, and disabled where it cannot be chosen.
/// </summary>
public partial class RemoveDependencyRowViewModel : ObservableObject
{
    private readonly DependencyRemovalNode? _node;
    private readonly Action<DependencyRemovalNode> _toggle;


    public RemoveDependencyRowViewModel(string name, int depth, DependencyRemovalNode? node, Action<DependencyRemovalNode> toggle)
    {
        Name = name;
        Depth = depth;
        _node = node;
        _toggle = toggle;
    }


    public string Name { get; }

    public int Depth { get; }

    /// <summary>A removed mod, which is not itself offered.</summary>
    public bool IsRoot => _node is null;

    [ObservableProperty]
    private DependencyRemovalCheck _check;

    /// <summary>
    /// Null in between. Clicking sets it, and the selection decides what that means; whatever the
    /// checkbox set is then replaced with what the selection says.
    /// </summary>
    public bool? IsChecked
    {
        get => Check switch
        {
            DependencyRemovalCheck.Removed => true,
            DependencyRemovalCheck.Partly => null,
            _ => false
        };
        set
        {
            if (_node is not null)
            {
                _toggle(_node);
            }

            OnPropertyChanged();
        }
    }

    public bool CanChoose => Check is DependencyRemovalCheck.Removed or DependencyRemovalCheck.Partly or DependencyRemovalCheck.Kept;

    public string? Tooltip => Check switch
    {
        DependencyRemovalCheck.Locked => "Locked. Remove it on its own.",
        DependencyRemovalCheck.NeededByKept => "Needed by a mod you keep",
        _ => null
    };


    public void Show(DependencyRemovalSelection selection)
    {
        if (_node is not null)
        {
            Check = selection.StateOf(_node);
        }
    }

    partial void OnCheckChanged(DependencyRemovalCheck value)
    {
        OnPropertyChanged(nameof(IsChecked));
        OnPropertyChanged(nameof(CanChoose));
        OnPropertyChanged(nameof(Tooltip));
    }
}
