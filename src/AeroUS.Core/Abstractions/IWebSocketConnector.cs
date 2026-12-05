using System.Net.WebSockets;

namespace AeroUS.Core.Abstractions;

/// <summary>
/// Opens an authenticated WebSocket connection. Abstracted for deterministic unit tests.
/// </summary>
public interface IWebSocketConnector
{
    Task<WebSocket> ConnectAsync(
        Uri uri,
        string authorizationHeader,
        CancellationToken cancellationToken = default);
}
