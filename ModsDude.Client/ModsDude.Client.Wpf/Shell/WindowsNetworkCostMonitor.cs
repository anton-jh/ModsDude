using Microsoft.Extensions.Logging;
using ModsDude.Client.Core.Connectivity;
using Windows.Networking.Connectivity;

namespace ModsDude.Client.Wpf.Shell;

/// <summary>Asks Windows what the internet connection costs, each time it is asked.</summary>
public sealed class WindowsNetworkCostMonitor : INetworkCostMonitor, IDisposable
{
    private readonly ILogger<WindowsNetworkCostMonitor> _logger;


    public WindowsNetworkCostMonitor(ILogger<WindowsNetworkCostMonitor> logger)
    {
        _logger = logger;

        NetworkInformation.NetworkStatusChanged += OnNetworkStatusChanged;
    }


    public event EventHandler? Changed;


    public bool IsMetered
    {
        get
        {
            try
            {
                if (NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost() is not ConnectionCost cost)
                {
                    return false;
                }

                return cost.NetworkCostType is NetworkCostType.Fixed or NetworkCostType.Variable
                    || cost.Roaming
                    || cost.ApproachingDataLimit
                    || cost.OverDataLimit;
            }
            catch (Exception exception)
            {
                // Unknown counts as not metered, as on a platform that can't say.
                _logger.LogWarning(exception, "Could not read what the internet connection costs.");

                return false;
            }
        }
    }


    public void Dispose()
    {
        NetworkInformation.NetworkStatusChanged -= OnNetworkStatusChanged;
    }


    private void OnNetworkStatusChanged(object sender)
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
