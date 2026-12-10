namespace ModsDude.Client.Core.Connectivity;

/// <summary>The answer where the platform can't say: never metered.</summary>
public sealed class UnmeteredNetwork : INetworkCostMonitor
{
    public bool IsMetered => false;

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }
}
