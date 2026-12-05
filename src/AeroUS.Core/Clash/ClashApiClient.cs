using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using AeroUS.Core.Abstractions;
using AeroUS.Core.Engine;

namespace AeroUS.Core.Clash;

/// <summary>
/// Talks to the loopback-only Clash API exposed by the sing-box process.
/// </summary>
public sealed class ClashApiClient : IClashApiClient
{
    public const string DelayTestUrl = "https://www.gstatic.com/generate_204";
    public const int DelayTimeoutMilliseconds = 5_000;

    private readonly HttpClient _httpClient;
    private readonly IWebSocketConnector _webSocketConnector;
    private readonly int _port;
    private readonly string _authorizationHeader;

    public ClashApiClient(
        HttpClient httpClient,
        ClashApiCredentials credentials,
        IWebSocketConnector? webSocketConnector = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(credentials);

        if (credentials.Port is <= IPEndPoint.MinPort or > IPEndPoint.MaxPort)
        {
            throw new ArgumentOutOfRangeException(nameof(credentials), "The Clash API port must be between 1 and 65535.");
        }

        if (string.IsNullOrWhiteSpace(credentials.Secret))
        {
            throw new ArgumentException("The Clash API bearer secret must not be empty.", nameof(credentials));
        }

        _httpClient = httpClient;
        _webSocketConnector = webSocketConnector ?? new ClientWebSocketConnector();
        _port = credentials.Port;
        _authorizationHeader = $"Bearer {credentials.Secret}";
    }

    public Task<JsonDocument> GetUsAutoProxyAsync(CancellationToken cancellationToken = default) =>
        GetJsonAsync(CreateHttpUri("/proxies/us-auto"), cancellationToken);

    public async Task<int> GetUsAutoDelayAsync(CancellationToken cancellationToken = default)
    {
        var query = $"?url={Uri.EscapeDataString(DelayTestUrl)}&timeout={DelayTimeoutMilliseconds}";
        using var document = await GetJsonAsync(
            CreateHttpUri("/proxies/us-auto/delay" + query),
            cancellationToken).ConfigureAwait(false);

        if (document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty("delay", out var delayElement) &&
            delayElement.TryGetInt32(out var delay) && delay >= 0)
        {
            return delay;
        }

        throw new InvalidDataException("The Clash API returned an invalid delay response for 'us-auto'.");
    }

    public Task<WebSocket> ConnectTrafficAsync(CancellationToken cancellationToken = default)
    {
        var uri = new UriBuilder(Uri.UriSchemeWs, IPAddress.Loopback.ToString(), _port, "/traffic").Uri;
        return _webSocketConnector.ConnectAsync(uri, _authorizationHeader, cancellationToken);
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = AuthenticationHeaderValue.Parse(_authorizationHeader);

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private Uri CreateHttpUri(string path) =>
        new Uri($"http://{IPAddress.Loopback}:{_port}{path}", UriKind.Absolute);
}
