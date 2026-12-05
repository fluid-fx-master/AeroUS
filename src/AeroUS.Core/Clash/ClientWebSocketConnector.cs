using System.Net.WebSockets;
using AeroUS.Core.Abstractions;

namespace AeroUS.Core.Clash;

/// <summary>
/// Opens a ClientWebSocket with the required bearer header.
/// </summary>
public sealed class ClientWebSocketConnector : IWebSocketConnector
{
    public async Task<WebSocket> ConnectAsync(
        Uri uri,
        string authorizationHeader,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationHeader);

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", authorizationHeader);
        try
        {
            await socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
