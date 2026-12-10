namespace ModsDude.Client.Core.Connectivity;

/// <summary>Whether the internet connection costs the user by the byte, so background downloads wait.</summary>
public interface INetworkCostMonitor
{
    /// <summary>Metered, roaming, or near or over its data limit.</summary>
    bool IsMetered { get; }

    /// <summary>Raised when <see cref="IsMetered"/> may have changed. Fired from whatever thread noticed.</summary>
    event EventHandler? Changed;
}
