using System.Windows.Controls;

namespace ModsDude.Client.Wpf.Mods;

public partial class ModPinsModal : UserControl
{
    public ModPinsModal()
    {
        InitializeComponent();
        Loaded += (_, __) => Focus();
    }
}
