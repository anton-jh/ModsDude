using Microsoft.Extensions.Logging;

namespace ModsDude.Client.Core.Sync;

public sealed class ContentStoreChanges(ILogger<ContentStoreChanges> logger) : IContentStoreChanges
{
    public event Action<string>? Changed;


    public void Notify(string storeRoot)
    {
        try
        {
            Changed?.Invoke(storeRoot);
        }
        catch (Exception exception)
        {
            // A listener's failure must not fail the store write that raised it.
            logger.LogError(exception, "A handler of a content store change failed for {Store}.", storeRoot);
        }
    }
}
