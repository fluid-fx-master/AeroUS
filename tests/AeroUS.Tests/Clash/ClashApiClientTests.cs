using System.Net;
using System.Net.WebSockets;
using System.Text;
using AeroUS.Core.Abstractions;
using AeroUS.Core.Clash;
using AeroUS.Core.Engine;
using NSubstitute;
using Xunit;

namespace AeroUS.Tests.Clash;

public sealed class ClashApiClientTests
{
    [Fact]
    public async Task Http_endpoints_use_loopback_and_bearer_authorization()
    {
        using var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var client = new ClashApiClient(httpClient, new ClashApiCredentials(23456, "unit-test-secret"));

        using var proxy = await client.GetUsAutoProxyAsync();
        var delay = await client.GetUsAutoDelayAsync();

        Assert.Equal("node-a", proxy.RootElement.GetProperty("now").GetString());
        Assert.Equal(37, delay);
        Assert.Equal("http://127.0.0.1:23456/proxies/us-auto", handler.Requests[0].Uri.AbsoluteUri);
        Assert.Equal("Bearer unit-test-secret", handler.Requests[0].Authorization);
        Assert.Equal("/proxies/us-auto/delay", handler.Requests[1].Uri.AbsolutePath);
        Assert.Contains("url=https%3A%2F%2Fwww.gstatic.com%2Fgenerate_204", handler.Requests[1].Uri.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timeout=5000", handler.Requests[1].Uri.Query, StringComparison.Ordinal);
        Assert.Equal("Bearer unit-test-secret", handler.Requests[1].Authorization);
    }

    [Fact]
    public async Task Traffic_websocket_uses_the_authenticated_loopback_endpoint()
    {
        var connector = Substitute.For<IWebSocketConnector>();
        connector.ConnectAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WebSocket>(new InvalidOperationException("captured test call")));
        using var httpClient = new HttpClient(new RecordingHandler());
        var client = new ClashApiClient(httpClient, new ClashApiCredentials(23456, "unit-test-secret"), connector);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectTrafficAsync());

        await connector.Received(1).ConnectAsync(
            Arg.Is<Uri>(uri => uri.Scheme == "ws" && uri.Host == "127.0.0.1" &&
                               uri.Port == 23456 && uri.AbsolutePath == "/traffic"),
            "Bearer unit-test-secret",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delay_endpoint_rejects_a_malformed_response()
    {
        using var handler = new RecordingHandler(delayResponse: "{\"notDelay\": 2}");
        using var httpClient = new HttpClient(handler);
        var client = new ClashApiClient(httpClient, new ClashApiCredentials(23456, "unit-test-secret"));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.GetUsAutoDelayAsync());
    }

    private sealed class RecordingHandler(string delayResponse = "{\"delay\":37}") : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(new RecordedRequest(
                request.RequestUri!,
                request.Headers.Authorization?.ToString()));

            var json = request.RequestUri!.AbsolutePath.EndsWith("/delay", StringComparison.Ordinal)
                ? delayResponse
                : "{\"name\":\"us-auto\",\"now\":\"node-a\"}";
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        }
    }

    private sealed record RecordedRequest(Uri Uri, string? Authorization);
}
