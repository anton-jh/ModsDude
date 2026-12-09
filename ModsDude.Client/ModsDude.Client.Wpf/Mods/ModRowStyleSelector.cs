using ModsDude.Client.Wpf.Shared.Behaviors;
using System.Windows;
using System.Windows.Controls;

namespace ModsDude.Client.Wpf.Mods;

/// <summary>
/// The picked state's row for what can be picked, and the read-only row for what is only there to be
/// seen, in a mod list that holds both.
/// </summary>
public sealed class ModRowStyleSelector : StyleSelector
{
    public Style? Selectable { get; set; }

    public Style? ReadOnly { get; set; }


    public override Style? SelectStyle(object item, DependencyObject container)
        => item is ISelectableRow ? Selectable : ReadOnly;
}
