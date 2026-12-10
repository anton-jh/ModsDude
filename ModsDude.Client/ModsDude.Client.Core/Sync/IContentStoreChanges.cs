namespace ModsDude.Client.Core.Sync;

/// <summary>Says when a blob lands in or leaves a store, by the store's root path.</summary>
public interface IContentStoreChanges
{
    /// <summary>Raised on the thread that changed the store.</summary>
    event Action<string>? Changed;

    void Notify(string storeRoot);
}
