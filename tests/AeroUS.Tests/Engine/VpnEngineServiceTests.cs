using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AeroUS.Core.Abstractions;
using AeroUS.Core.Config;
using AeroUS.Core.Engine;
using NSubstitute;
using Xunit;

namespace AeroUS.Tests.Engine;

public sealed class VpnEngineServiceTests
{
    private const string Profile = """
        {
          "inbounds": [{ "type": "tun", "tag": "tun-in" }],
          "outbounds": [
            { "tag": "us-auto", "type": "urltest", "outbounds": ["node-a"] },
            { "tag": "node-a", "type": "vless", "server": "vpn.example.com" }
          ],
          "route": {
            "rules": [],
            "rule_set": [
              { "tag": "geosite-ir", "type": "local", "format": "binary", "path": "rules/geosite-ir.srs" },
              { "tag": "geoip-ir", "type": "local", "format": "binary", "path": "rules/geoip-ir.srs" }
            ]
          }
        }
        """;

    [Fact]
    public async Task Connect_transitions_through_connecting_and_connected_then_disconnects()
    {
        using var directory = new TemporaryProfileDirectory();
        var processRunner = Substitute.For<IProcessRunner>();
        processRunner.StartAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Guid.NewGuid()));
        processRunner.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var apiClient = CreateHealthyApiClient();
        var factory = Substitute.For<IClashApiClientFactory>();
        factory.Create(Arg.Any<ClashApiCredentials>()).Returns(apiClient);
        var monitor = new TestNetworkMonitor();
        await using var service = CreateService(directory.Root, processRunner, monitor, factory);
        var states = new List<VpnConnectionState>();
        service.StateChanged += (_, _) => states.Add(service.State);

        await service.ConnectAsync();
        await service.ConnectAsync();

        Assert.Equal(VpnConnectionState.Connected, service.State);
        Assert.Null(service.LastError);
        Assert.Equal(new[] { VpnConnectionState.Connecting, VpnConnectionState.Connected }, states);
        await processRunner.Received(1).StartAsync(
            Arg.Is<string>(json => json.Contains("127.0.0.1:", StringComparison.Ordinal) &&
                                   json.Contains("vpn.example.com", StringComparison.Ordinal)),
            directory.Root,
            Arg.Any<CancellationToken>());
        await apiClient.Received(1).GetUsAutoProxyAsync(Arg.Any<CancellationToken>());
        await apiClient.Received(1).GetUsAutoDelayAsync(Arg.Any<CancellationToken>());

        await service.DisconnectAsync();

        Assert.Equal(VpnConnectionState.Disconnected, service.State);
        await processRunner.Received(1).StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Connect_publishes_live_traffic_rates_and_ping_from_the_clash_api()
    {
        using var directory = new TemporaryProfileDirectory();
        var processRunner = Substitute.For<IProcessRunner>();
        processRunner.StartAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Guid.NewGuid()));
        processRunner.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var apiClient = CreateHealthyApiClient();
        var trafficSocket = new TrafficSampleWebSocket("{\"up\":125000,\"down\":250000}");
        apiClient.ConnectTrafficAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<WebSocket>(trafficSocket));
        var factory = Substitute.For<IClashApiClientFactory>();
        factory.Create(Arg.Any<ClashApiCredentials>()).Returns(apiClient);

        await using var service = CreateService(directory.Root, processRunner, new TestNetworkMonitor(), factory);
        var trafficReceived = new TaskCompletionSource<VpnTelemetrySnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.TelemetryChanged += (_, eventArgs) =>
        {
            if (eventArgs.Snapshot.DownloadMbps is not null && eventArgs.Snapshot.UploadMbps is not null)
            {
                trafficReceived.TrySetResult(eventArgs.Snapshot);
            }
        };

        await service.ConnectAsync();
        var telemetry = await trafficReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(2d, telemetry.DownloadMbps);
        Assert.Equal(1d, telemetry.UploadMbps);
        Assert.Equal(42, telemetry.PingMilliseconds);
        Assert.Equal(42, service.Telemetry.PingMilliseconds);

        await service.DisconnectAsync();
    }

    [Fact]
    public async Task Failed_controller_readiness_rolls_back_the_process_and_state()
    {
        using var directory = new TemporaryProfileDirectory();
        var processRunner = Substitute.For<IProcessRunner>();
        processRunner.StartAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Guid.NewGuid()));
        processRunner.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var apiClient = Substitute.For<IClashApiClient>();
        apiClient.GetUsAutoProxyAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<JsonDocument>(new HttpRequestException("API unavailable")));
        var factory = Substitute.For<IClashApiClientFactory>();
        factory.Create(Arg.Any<ClashApiCredentials>()).Returns(apiClient);
        await using var service = CreateService(directory.Root, processRunner, new TestNetworkMonitor(), factory);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => service.ConnectAsync());

        Assert.Equal("API unavailable", exception.Message);
        Assert.Equal(VpnConnectionState.Disconnected, service.State);
        Assert.Contains("API unavailable", service.LastError, StringComparison.Ordinal);
        await processRunner.Received(1).StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Connect_retries_transient_controller_startup_failures()
    {
        using var directory = new TemporaryProfileDirectory();
        var processRunner = Substitute.For<IProcessRunner>();
        processRunner.StartAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Guid.NewGuid()));
        processRunner.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var apiClient = CreateHealthyApiClient();
        var apiCalls = 0;
        apiClient.GetUsAutoProxyAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref apiCalls) == 1)
            {
                return Task.FromException<JsonDocument>(new HttpRequestException("controller starting"));
            }

            return Task.FromResult(JsonDocument.Parse("{\"now\":\"node-a\"}"));
        });
        var factory = Substitute.For<IClashApiClientFactory>();
        factory.Create(Arg.Any<ClashApiCredentials>()).Returns(apiClient);
        await using var service = CreateService(directory.Root, processRunner, new TestNetworkMonitor(), factory);

        await service.ConnectAsync();

        Assert.Equal(VpnConnectionState.Connected, service.State);
        await apiClient.Received(2).GetUsAutoProxyAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Connect_reallocates_the_port_and_secret_after_a_bind_conflict()
    {
        using var directory = new TemporaryProfileDirectory();
        using var processRunner = new PortConflictProcessRunner();
        var apiClient = CreateHealthyApiClient();
        var credentialsUsed = new List<ClashApiCredentials>();
        var factory = Substitute.For<IClashApiClientFactory>();
        factory.Create(Arg.Any<ClashApiCredentials>()).Returns(callInfo =>
        {
            credentialsUsed.Add(callInfo.Arg<ClashApiCredentials>());
            return apiClient;
        });
        await using var service = CreateService(directory.Root, processRunner, new TestNetworkMonitor(), factory);

        await service.ConnectAsync();

        Assert.Equal(VpnConnectionState.Connected, service.State);
        Assert.Equal(2, processRunner.StartCalls);
        Assert.Equal(2, credentialsUsed.Count);
        Assert.NotEqual(processRunner.ConflictedPort, processRunner.SuccessfulPort);
        Assert.NotEqual(credentialsUsed[0].Port, credentialsUsed[1].Port);
        Assert.NotEqual(credentialsUsed[0].Secret, credentialsUsed[1].Secret);

        await service.DisconnectAsync();
    }

    [Fact]
    public async Task Unexpected_process_exit_updates_state_and_surfaces_exit_code()
    {
        using var directory = new TemporaryProfileDirectory();
        var processRunner = new TestProcessRunner();
        var factory = Substitute.For<IClashApiClientFactory>();
        var apiClient = CreateHealthyApiClient();
        factory.Create(Arg.Any<ClashApiCredentials>()).Returns(apiClient);
        await using var service = CreateService(directory.Root, processRunner, new TestNetworkMonitor(), factory);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.StateChanged += (_, _) =>
        {
            if (service.State == VpnConnectionState.Disconnected && service.LastError?.Contains("exit code 17", StringComparison.Ordinal) == true)
            {
                disconnected.TrySetResult();
            }
        };
        await service.ConnectAsync();

        processRunner.RaiseUnexpectedExit(17);
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(VpnConnectionState.Disconnected, service.State);
        Assert.Equal("sing-box exited unexpectedly (exit code 17).", service.LastError);
        Assert.Equal(0, processRunner.StopCalls);
    }

    [Fact]
    public async Task Stale_exit_notification_does_not_disconnect_a_newer_process_instance()
    {
        using var directory = new TemporaryProfileDirectory();
        var processRunner = new TestProcessRunner();
        var factory = Substitute.For<IClashApiClientFactory>();
        var apiClient = CreateHealthyApiClient();
        factory.Create(Arg.Any<ClashApiCredentials>()).Returns(apiClient);
        await using var service = CreateService(directory.Root, processRunner, new TestNetworkMonitor(), factory);

        await service.ConnectAsync();
        var oldProcessInstance = processRunner.ProcessInstanceId!.Value;
        await service.DisconnectAsync();
        await service.ConnectAsync();
        var currentProcessInstance = processRunner.ProcessInstanceId!.Value;

        Assert.NotEqual(oldProcessInstance, currentProcessInstance);
        processRunner.RaiseUnexpectedExit(oldProcessInstance, 1);

        Assert.Equal(VpnConnectionState.Connected, service.State);
        Assert.Null(service.LastError);
    }

    [Fact]
    public async Task Network_change_triggers_an_authenticated_api_retest_without_restarting_engine()
    {
        using var directory = new TemporaryProfileDirectory();
        var processRunner = Substitute.For<IProcessRunner>();
        processRunner.StartAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Guid.NewGuid()));
        processRunner.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var apiClient = CreateHealthyApiClient();
        var secondDelayRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayCalls = 0;
        apiClient.GetUsAutoDelayAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref delayCalls) >= 2)
            {
                secondDelayRequest.TrySetResult();
            }

            return Task.FromResult(42);
        });
        var factory = Substitute.For<IClashApiClientFactory>();
        factory.Create(Arg.Any<ClashApiCredentials>()).Returns(apiClient);
        var monitor = new TestNetworkMonitor();
        await using var service = CreateService(directory.Root, processRunner, monitor, factory);
        await service.ConnectAsync();

        monitor.RaiseNetworkChanged();
        await secondDelayRequest.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(VpnConnectionState.Connected, service.State);
        await apiClient.Received(2).GetUsAutoDelayAsync(Arg.Any<CancellationToken>());
        await processRunner.Received(1).StartAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await processRunner.DidNotReceive().StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Failed_network_retest_keeps_the_engine_running_for_sing_box_urltest_failover()
    {
        using var directory = new TemporaryProfileDirectory();
        var processRunner = Substitute.For<IProcessRunner>();
        processRunner.StartAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Guid.NewGuid()));
        processRunner.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var apiClient = CreateHealthyApiClient();
        var delayCalls = 0;
        apiClient.GetUsAutoDelayAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var call = Interlocked.Increment(ref delayCalls);
            if (call == 1 || call > 2)
            {
                return Task.FromResult(42);
            }

            return Task.FromException<int>(new HttpRequestException("temporary outage"));
        });
        var factory = Substitute.For<IClashApiClientFactory>();
        factory.Create(Arg.Any<ClashApiCredentials>()).Returns(apiClient);
        await using var service = CreateService(directory.Root, processRunner, new TestNetworkMonitor(), factory);
        var errorNotifications = new List<string?>();
        service.LastErrorChanged += (_, _) => errorNotifications.Add(service.LastError);
        await service.ConnectAsync();

        await service.RetestAsync();

        Assert.Equal(VpnConnectionState.Connected, service.State);
        Assert.Contains("Network re-test failed", service.LastError, StringComparison.Ordinal);
        Assert.Contains("temporary outage", service.LastError, StringComparison.Ordinal);
        Assert.Single(errorNotifications);
        Assert.Contains("temporary outage", errorNotifications[0] ?? string.Empty, StringComparison.Ordinal);

        await service.RetestAsync();

        Assert.Null(service.LastError);
        Assert.Equal(2, errorNotifications.Count);
        Assert.Null(errorNotifications[1]);
        await processRunner.DidNotReceive().StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Retest_timeout_releases_the_engine_gate_so_disconnect_can_proceed()
    {
        using var directory = new TemporaryProfileDirectory();
        var processRunner = Substitute.For<IProcessRunner>();
        processRunner.StartAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Guid.NewGuid()));
        processRunner.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var apiClient = Substitute.For<IClashApiClient>();
        var proxyCalls = 0;
        apiClient.GetUsAutoProxyAsync(Arg.Any<CancellationToken>()).Returns(callInfo =>
        {
            var call = Interlocked.Increment(ref proxyCalls);
            return call == 1
                ? Task.FromResult(JsonDocument.Parse("{\"now\":\"node-a\"}"))
                : WaitForCancellationAsync(callInfo.Arg<CancellationToken>());
        });
        apiClient.GetUsAutoDelayAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(42));
        apiClient.ConnectTrafficAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<WebSocket>(new TrafficSampleWebSocket("{}")));
        var factory = Substitute.For<IClashApiClientFactory>();
        factory.Create(Arg.Any<ClashApiCredentials>()).Returns(apiClient);
        await using var service = CreateService(
            directory.Root,
            processRunner,
            new TestNetworkMonitor(),
            factory,
            TimeSpan.FromMilliseconds(100));
        await service.ConnectAsync();

        await service.RetestAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(VpnConnectionState.Connected, service.State);
        Assert.Equal("Network re-test timed out.", service.LastError);
        await service.DisconnectAsync();
        Assert.Equal(VpnConnectionState.Disconnected, service.State);
        await processRunner.Received(1).StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Invalid_profile_does_not_start_or_stop_the_engine()
    {
        using var directory = new TemporaryProfileDirectory();
        var processRunner = Substitute.For<IProcessRunner>();
        var factory = Substitute.For<IClashApiClientFactory>();
        var service = new VpnEngineService(
            processRunner,
            new TestNetworkMonitor(),
            factory,
            new PortAllocator(),
            new ProfileValidator(),
            new RuntimeConfigBuilder(),
            "{ invalid-json",
            directory.Root);
        await using (service)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => service.ConnectAsync());
            await processRunner.DidNotReceive().StartAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
            await processRunner.DidNotReceive().StopAsync(Arg.Any<CancellationToken>());
            Assert.Equal(VpnConnectionState.Disconnected, service.State);
        }
    }

    [Fact]
    public async Task Stop_failure_keeps_state_and_process_handle_for_cleanup_retry()
    {
        using var directory = new TemporaryProfileDirectory();
        var processRunner = Substitute.For<IProcessRunner>();
        processRunner.StartAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Guid.NewGuid()));
        var stopCalls = 0;
        processRunner.StopAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref stopCalls) == 1)
            {
                return Task.FromException(new IOException("stop failed"));
            }

            return Task.CompletedTask;
        });
        var factory = Substitute.For<IClashApiClientFactory>();
        var apiClient = CreateHealthyApiClient();
        factory.Create(Arg.Any<ClashApiCredentials>()).Returns(apiClient);
        await using var service = CreateService(directory.Root, processRunner, new TestNetworkMonitor(), factory);
        await service.ConnectAsync();

        await Assert.ThrowsAsync<IOException>(() => service.DisconnectAsync());

        Assert.Equal(VpnConnectionState.Connected, service.State);
        Assert.Equal("stop failed", service.LastError);

        await service.DisconnectAsync();

        Assert.Equal(VpnConnectionState.Disconnected, service.State);
        Assert.Null(service.LastError);
        await processRunner.Received(2).StopAsync(Arg.Any<CancellationToken>());
    }

    private static async Task<JsonDocument> WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return JsonDocument.Parse("{}");
    }

    private static VpnEngineService CreateService(
        string baseDirectory,
        IProcessRunner processRunner,
        INetworkMonitor networkMonitor,
        IClashApiClientFactory factory,
        TimeSpan? retestTimeout = null) =>
        new(
            processRunner,
            networkMonitor,
            factory,
            new PortAllocator(),
            new ProfileValidator(),
            new RuntimeConfigBuilder(),
            Profile,
            baseDirectory,
            retestTimeout);

    private static IClashApiClient CreateHealthyApiClient()
    {
        var client = Substitute.For<IClashApiClient>();
        client.GetUsAutoProxyAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(JsonDocument.Parse("{\"now\":\"node-a\"}")));
        client.GetUsAutoDelayAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(42));
        client.ConnectTrafficAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<WebSocket>(new TrafficSampleWebSocket("{}")));
        return client;
    }

    private sealed class TrafficSampleWebSocket(string json) : WebSocket
    {
        private readonly byte[] _frame = Encoding.UTF8.GetBytes(json);
        private int _readCount;
        private WebSocketState _state = WebSocketState.Open;

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => _state;

        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _readCount) == 1)
            {
                Array.Copy(_frame, 0, buffer.Array!, buffer.Offset, _frame.Length);
                return Task.FromResult(new WebSocketReceiveResult(
                    _frame.Length,
                    WebSocketMessageType.Text,
                    endOfMessage: true));
            }

            return WaitForCancellationAsync(cancellationToken);
        }

        public override Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken) => Task.CompletedTask;

        private static async Task<WebSocketReceiveResult> WaitForCancellationAsync(
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, endOfMessage: true);
        }
    }

    private sealed class TestProcessRunner : IProcessRunner
    {
        public event EventHandler<ProcessExitedEventArgs>? UnexpectedExit;

        public int StopCalls { get; private set; }

        public Guid? ProcessInstanceId { get; private set; }

        public Task<Guid> StartAsync(string configJson, string workingDirectory, CancellationToken cancellationToken = default)
        {
            ProcessInstanceId = Guid.NewGuid();
            return Task.FromResult(ProcessInstanceId.Value);
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            StopCalls++;
            return Task.CompletedTask;
        }

        public void RaiseUnexpectedExit(int? exitCode) =>
            RaiseUnexpectedExit(
                ProcessInstanceId ?? throw new InvalidOperationException("The process has not started."),
                exitCode);

        public void RaiseUnexpectedExit(Guid processInstanceId, int? exitCode) =>
            UnexpectedExit?.Invoke(this, new ProcessExitedEventArgs(processInstanceId, exitCode));
    }

    private sealed class PortConflictProcessRunner : IProcessRunner, IDisposable
    {
        private TcpListener? _simulatedOtherProcess;

        public event EventHandler<ProcessExitedEventArgs>? UnexpectedExit;

        public int StartCalls { get; private set; }

        public int? ConflictedPort { get; private set; }

        public int? SuccessfulPort { get; private set; }

        public Guid? ProcessInstanceId { get; private set; }

        public Task<Guid> StartAsync(string configJson, string workingDirectory, CancellationToken cancellationToken = default)
        {
            using var document = JsonDocument.Parse(configJson);
            var endpoint = document.RootElement
                .GetProperty("experimental")
                .GetProperty("clash_api")
                .GetProperty("external_controller")
                .GetString()!;
            var port = int.Parse(endpoint[(endpoint.LastIndexOf(':') + 1)..]);
            StartCalls++;

            if (StartCalls == 1)
            {
                ConflictedPort = port;
                _simulatedOtherProcess = new TcpListener(IPAddress.Loopback, port);
                _simulatedOtherProcess.Start();
                throw new ClashApiPortConflictException("The local controller port was claimed during startup.");
            }

            SuccessfulPort = port;
            ProcessInstanceId = Guid.NewGuid();
            return Task.FromResult(ProcessInstanceId.Value);
        }

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void RaiseUnexpectedExit(int? exitCode) =>
            UnexpectedExit?.Invoke(this, new ProcessExitedEventArgs(
                ProcessInstanceId ?? throw new InvalidOperationException("The process has not started."),
                exitCode));

        public void Dispose() => _simulatedOtherProcess?.Stop();
    }

    private sealed class TestNetworkMonitor : INetworkMonitor
    {
        public event EventHandler? NetworkChanged;

        public void RaiseNetworkChanged() => NetworkChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class TemporaryProfileDirectory : IDisposable
    {
        public TemporaryProfileDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "AeroUS.VpnEngineTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(Root, "rules"));
            File.WriteAllText(Path.Combine(Root, "rules", "geosite-ir.srs"), "test rule data");
            File.WriteAllText(Path.Combine(Root, "rules", "geoip-ir.srs"), "test rule data");
        }

        public string Root { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
