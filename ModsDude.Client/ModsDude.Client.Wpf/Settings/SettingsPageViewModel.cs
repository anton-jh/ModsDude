using ModsDude.Client.Wpf.Shell;
using ModsDude.Client.Wpf.Shell.Navigation;
using ModsDude.Client.Wpf.Shell.Sidebar;
using ModsDude.Client.Wpf.Storage;

namespace ModsDude.Client.Wpf.Settings;

/// <summary>Machine-wide settings, as a sheet with a sidebar of its pages: General and Storage.</summary>
public sealed class SettingsPageViewModel : PageViewModel, INavigationHost, IDisposable
{
    public SettingsPageViewModel(
        NavigationManager navigationManager,
        IFactory<GeneralSettingsPageViewModel> generalPageViewModelFactory,
        IFactory<StoragePageViewModel> storagePageViewModelFactory)
    {
        NavManager = navigationManager;

        var general = new MenuItemViewModel("General", generalPageViewModelFactory.Create).WithIcon(MenuIcons.General);
        var storage = new MenuItemViewModel("Storage", storagePageViewModelFactory.Create).WithIcon(MenuIcons.Storage);

        MenuItems = [general, storage];

        NavManager.Selected = general;
    }


    public NavigationManager NavManager { get; }

    public IReadOnlyList<MenuItemViewModel> MenuItems { get; }


    public void Dispose()
    {
        NavManager.Dispose();
    }
}
