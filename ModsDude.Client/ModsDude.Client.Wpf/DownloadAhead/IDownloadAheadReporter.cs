namespace ModsDude.Client.Wpf.DownloadAhead;

/// <summary>
/// Starts downloading ahead, and shows it: one progress strip task per revision, and the
/// background-problem notice while files wait to be tried again.
/// </summary>
public interface IDownloadAheadReporter : IDisposable
{
    void Start();
}
