namespace AeroUS.Core.Abstractions;

/// <summary>
/// Reports operating-system network changes so the engine can re-test its selected route.
/// </summary>
public interface INetworkMonitor
{
    event EventHandler? NetworkChanged;
}
