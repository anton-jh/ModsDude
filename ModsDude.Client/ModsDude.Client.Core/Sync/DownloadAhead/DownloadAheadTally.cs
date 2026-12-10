namespace ModsDude.Client.Core.Sync.DownloadAhead;

/// <summary>How far one revision's download has got. Guarded by the service's lock.</summary>
internal sealed class DownloadAheadTally(string profileName)
{
    private readonly Dictionary<(string, string), long> _active = [];
    private int _done;
    private long _doneBytes;


    public void Add(DownloadAheadItem item) => _active[item.Id] = item.SizeBytes;

    public void Finish(DownloadAheadItem item)
    {
        if (_active.Remove(item.Id, out var size))
        {
            _done++;
            _doneBytes += size;
        }
    }

    /// <summary>A blob that ended without being stored: failed, or no longer wanted. It leaves the count.</summary>
    public void Remove(DownloadAheadItem item) => _active.Remove(item.Id);

    /// <returns>Null while nothing of this revision is downloading or queued.</returns>
    public DownloadAheadProgress? Describe(DownloadAheadKey key, IReadOnlyDictionary<(string, string), DownloadAheadService.Running> running)
    {
        if (_active.Count == 0)
        {
            return null;
        }

        var transferred = _doneBytes + _active.Keys.Sum(x => running.GetValueOrDefault(x)?.Transferred ?? 0);

        return new DownloadAheadProgress(key, profileName, _done, _done + _active.Count, transferred, _doneBytes + _active.Values.Sum());
    }
}
