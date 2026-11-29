namespace ModsDude.Client.Wpf.Mods;

/// <summary>
/// Runs <see cref="Core.Mods.IModAttributeBackfill"/> in the background, in the progress strip, for the
/// moments that can leave versions to tag: the repo list arriving after sign-in, and a finished
/// download into a content store.
/// </summary>
public interface IModAttributeBackfillRunner : IDisposable
{
    /// <summary>
    /// Starts a run and returns at once. A request made while one runs is merged into one more run
    /// after it; a request after <see cref="IDisposable.Dispose"/> does nothing.
    /// </summary>
    void Request();
}
