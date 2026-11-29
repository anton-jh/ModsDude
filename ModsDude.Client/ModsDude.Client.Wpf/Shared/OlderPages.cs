using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace ModsDude.Client.Wpf.Shared;

/// <summary>What the shared "Load older" control binds to, whatever the history is a history of.</summary>
public abstract partial class OlderPages : ObservableObject
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadOlderCommand))]
    private bool _hasOlder;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadOlderCommand))]
    private bool _isLoading;


    protected abstract Task LoadOlderAsync();

    private bool CanLoadOlder() => HasOlder && IsLoading is false;

    [RelayCommand(CanExecute = nameof(CanLoadOlder))]
    private Task LoadOlder() => LoadOlderAsync();
}


/// <summary>
/// A history read newest first, a page at a time: a reload reads it again from the top, and Load
/// older adds the next older page below what is shown.
/// </summary>
/// <remarks>
/// Both go through one <see cref="LatestLoad"/>, so a reload supersedes a Load older still in flight
/// and only the newest answer is shown. <typeparamref name="TWindow"/> is everything read so far,
/// immutable, so a superseded read changes nothing.
/// </remarks>
public sealed class OlderPages<TWindow> : OlderPages where TWindow : class
{
    private readonly LatestLoad _load;
    private readonly Func<TWindow, bool> _hasOlder;
    private readonly Action<TWindow> _reset;
    private readonly Action<TWindow> _append;
    private readonly Func<Exception, Task> _fail;

    private Func<TWindow, CancellationToken, Task<TWindow>>? _older;


    /// <param name="setLoading">Mirrors <see cref="OlderPages.IsLoading"/> onto the page.</param>
    /// <param name="hasOlder">Whether a window has older pages left to read.</param>
    /// <param name="reset">Shows a reloaded window in place of whatever was shown.</param>
    /// <param name="append">Shows a window that is the one shown with an older page added below.</param>
    /// <param name="fail">Says why the newest read failed. What is shown stays.</param>
    public OlderPages(
        Action<bool> setLoading,
        Func<TWindow, bool> hasOlder,
        Action<TWindow> reset,
        Action<TWindow> append,
        Func<Exception, Task> fail,
        ILogger logger,
        CancellationToken lifetime)
    {
        _hasOlder = hasOlder;
        _reset = reset;
        _append = append;
        _fail = fail;
        _load = new LatestLoad(
            loading =>
            {
                IsLoading = loading;
                setLoading(loading);
            },
            logger,
            lifetime);
    }


    /// <summary>Everything read so far, or <c>null</c> before the first read.</summary>
    public TWindow? Window { get; private set; }

    /// <summary>
    /// Reads from the newest page again, and on down while <paramref name="readFurther"/> asks for it
    /// and older pages remain: to keep the depth the user had loaded, or to reach a row a link points at.
    /// </summary>
    /// <param name="newest">Reads the newest page.</param>
    /// <param name="older">Reads the next older page and adds it to a window. Kept for Load older.</param>
    public Task ReloadAsync(
        Func<CancellationToken, Task<TWindow>> newest,
        Func<TWindow, CancellationToken, Task<TWindow>> older,
        Func<TWindow, bool>? readFurther = null)
    {
        _older = older;

        return _load.RunAsync(
            async token =>
            {
                var window = await newest(token);

                while (_hasOlder(window) && readFurther?.Invoke(window) is true)
                {
                    window = await older(window, token);
                }

                return window;
            },
            window => Show(window, _reset),
            _fail);
    }

    /// <summary>Stops whatever is loading and forgets what was read, for a history that is no longer shown.</summary>
    public void Clear()
    {
        _load.Cancel();
        _older = null;
        Window = null;
        HasOlder = false;
    }

    protected override Task LoadOlderAsync()
    {
        if (Window is not TWindow window || _older is not { } older)
        {
            return Task.CompletedTask;
        }

        return _load.RunAsync(token => older(window, token), next => Show(next, _append), _fail);
    }


    private void Show(TWindow window, Action<TWindow> show)
    {
        Window = window;
        HasOlder = _hasOlder(window);

        show(window);
    }
}
