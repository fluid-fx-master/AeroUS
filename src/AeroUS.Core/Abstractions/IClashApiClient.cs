using System.Net.WebSockets;
using System.Text.Json;

namespace AeroUS.Core.Abstractions;

/// <summary>
/// Authenticated client for AeroUS's local sing-box Clash API endpoints.
/// </summary>
public interface IClashApiClient
{
    Task<JsonDocument> GetUsAutoProxyAsync(CancellationToken cancellationToken = default);

    Task<int> GetUsAutoDelayAsync(CancellationToken cancellationToken = default);

    Task<WebSocket> ConnectTrafficAsync(CancellationToken cancellationToken = default);
}
