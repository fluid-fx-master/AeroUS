using AeroUS.Core.Abstractions;
using AeroUS.Core.Engine;

namespace AeroUS.Core.Clash;

/// <summary>
/// Creates per-session Clash API clients while reusing the application's HttpClient.
/// </summary>
public sealed class ClashApiClientFactory : IClashApiClientFactory
{
    private readonly HttpClient _httpClient;
    private readonly IWebSocketConnector _webSocketConnector;

    public ClashApiClientFactory(HttpClient httpClient, IWebSocketConnector? webSocketConnector = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _webSocketConnector = webSocketConnector ?? new ClientWebSocketConnector();
    }

    public IClashApiClient Create(ClashApiCredentials credentials) =>
        new ClashApiClient(_httpClient, credentials, _webSocketConnector);
}
