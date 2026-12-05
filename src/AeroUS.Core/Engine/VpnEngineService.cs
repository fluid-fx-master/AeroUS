using System.Buffers;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using AeroUS.Core.Abstractions;
using AeroUS.Core.Clash;
using AeroUS.Core.Config;

namespace AeroUS.Core.Engine;

/// <summary>
/// Coordinates profile validation, runtime configuration, sing-box lifetime, and
/// authenticated readiness checks for a single VPN session.
/// </summary>
public sealed class VpnEngineService : IAsyncDisposable
{
    private readonly IProcessRunner _processRunner;
    private readonly INetworkMonitor _networkMonitor;
    private readonly IClashApiClientFactory _clashApiClientFactory;
    private readonly PortAllocator _portAllocator;
    private readonly ProfileValidator _profileValidator;
    private readonly RuntimeConfigBuilder _runtimeConfigBuilder;
    private readonly string _profileJson;
    private readonly string _workingDirectory;
    private readonly TimeSpan _retestTimeout;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly object _telemetryLock = new();

    private IClashApiClient? _clashApiClient;
    private Guid? _processInstanceId;
    private bool _processStarted;
    private bool _disposed;
    private VpnTelemetrySnapshot _telemetry = VpnTelemetrySnapshot.Empty;
    private CancellationTokenSource? _telemetryCancellation;
    private Task? _trafficMonitorTask;
    private Task? _pingMonitorTask;

    private static readonly TimeSpan TrafficReconnectDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PingPollInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PingRequestTimeout = TimeSpan.FromSeconds(7);
    private const int MaximumTrafficFrameBytes = 64 * 1024;

    public VpnEngineService(
        IProcessRunner processRunner,
        INetworkMonitor networkMonitor,
        IClashApiClientFactory clashApiClientFactory,
        PortAllocator portAllocator,
        ProfileValidator profileValidator,
        RuntimeConfigBuilder runtimeConfigBuilder,
        string profileJson,
        string workingDirectory,
        TimeSpan? retestTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(networkMonitor);
        ArgumentNullException.ThrowIfNull(clashApiClientFactory);
        ArgumentNullException.ThrowIfNull(portAllocator);
        ArgumentNullException.ThrowIfNull(profileValidator);
        ArgumentNullException.ThrowIfNull(runtimeConfigBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        _processRunner = processRunner;
        _networkMonitor = networkMonitor;
        _clashApiClientFactory = clashApiClientFactory;
        _portAllocator = portAllocator;
        _profileValidator = profileValidator;
        _runtimeConfigBuilder = runtimeConfigBuilder;
        _profileJson = profileJson ?? string.Empty;
        _workingDirectory = Path.GetFullPath(workingDirectory);
        _retestTimeout = retestTimeout ?? TimeSpan.FromSeconds(8);
        if (_retestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retestTimeout), "The retest timeout must be positive.");
        }

        _networkMonitor.NetworkChanged += OnNetworkChanged;
        _processRunner.UnexpectedExit += OnUnexpectedProcessExit;
    }

    public VpnConnectionState State { get; private set; } = VpnConnectionState.Disconnected;

    public string? LastError { get; private set; }

    public VpnTelemetrySnapshot Telemetry
    {
        get
        {
            lock (_telemetryLock)
            {
                return _telemetry;
            }
        }
    }

    public event EventHandler? StateChanged;

    public event EventHandler? LastErrorChanged;

    public event EventHandler<VpnTelemetryChangedEventArgs>? TelemetryChanged;

    /// <summary>
    /// Starts sing-box with a fresh local API port and secret, then waits for the
    /// authenticated controller and urltest delay endpoint to respond.
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (State == VpnConnectionState.Connected)
            {
                return;
            }

            if (State == VpnConnectionState.Connecting || _processStarted)
            {
                throw new InvalidOperationException(
                    "An engine start or cleanup is still pending; disconnect before reconnecting.");
            }

            SetTelemetry(VpnTelemetrySnapshot.Empty);
            SetState(VpnConnectionState.Connecting);
            SetLastError(null);
            var startAttempted = false;

            try
            {
                var validation = _profileValidator.Validate(_profileJson, _workingDirectory);
                if (!validation.IsValid)
                {
                    throw new InvalidDataException(
                        "Profile validation failed: " + string.Join("; ", validation.Errors));
                }

                for (var attempt = 1; attempt <= PortConflictAttempts; attempt++)
                {
                    var credentials = _portAllocator.Allocate();
                    var runtimeConfig = _runtimeConfigBuilder.Build(_profileJson, credentials);
                    _clashApiClient = _clashApiClientFactory.Create(credentials);

                    startAttempted = true;
                    try
                    {
                        _processInstanceId = await _processRunner.StartAsync(
                            runtimeConfig,
                            _workingDirectory,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (ClashApiPortConflictException) when (attempt < PortConflictAttempts)
                    {
                        // The runner reports a bind conflict distinctly; release any partial start and
                        // retry with a newly allocated port and fresh bearer secret.
                        await _processRunner.StopAsync(CancellationToken.None).ConfigureAwait(false);
                        _processStarted = false;
                        _processInstanceId = null;
                        _clashApiClient = null;
                        startAttempted = false;
                        continue;
                    }

                    _processStarted = true;
                    await WaitForControllerReadyAsync(_clashApiClient, cancellationToken).ConfigureAwait(false);
                    var initialPing = await _clashApiClient.GetUsAutoDelayAsync(cancellationToken)
                        .ConfigureAwait(false);

                    SetPingMilliseconds(initialPing);
                    SetLastError(null);
                    SetState(VpnConnectionState.Connected);
                    StartTelemetryMonitoring(_clashApiClient);
                    return;
                }

                throw new InvalidOperationException("Could not allocate a free Clash API port after bounded retries.");
            }
            catch (Exception exception)
            {
                Exception? stopException = null;
                if (startAttempted || _processStarted)
                {
                    try
                    {
                        await _processRunner.StopAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception cleanupException)
                    {
                        stopException = cleanupException;
                    }
                }

                if (stopException is null)
                {
                    _processStarted = false;
                    _processInstanceId = null;
                    _clashApiClient = null;
                    SetTelemetry(VpnTelemetrySnapshot.Empty);
                    SetState(VpnConnectionState.Disconnected);
                }
                else
                {
                    // Retain the process/client handles so DisconnectAsync can retry cleanup.
                    _processStarted = true;
                }

                SetLastError(stopException is null
                    ? exception.Message
                    : $"{exception.Message} (process cleanup also failed: {stopException.Message})");
                throw;
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>
    /// Stops the engine and returns to the disconnected state. Safe to call repeatedly.
    /// </summary>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_processStarted)
            {
                try
                {
                    await _processRunner.StopAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    // Keep the process flag, client, and current state so cleanup can be retried.
                    SetLastError(exception.Message);
                    throw;
                }
            }

            await StopTelemetryMonitoringAsync().ConfigureAwait(false);
            _processStarted = false;
            _processInstanceId = null;
            _clashApiClient = null;
            SetTelemetry(VpnTelemetrySnapshot.Empty);
            SetState(VpnConnectionState.Disconnected);
            SetLastError(null);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private const int PortConflictAttempts = 3;
    private const int ControllerReadyAttempts = 6;
    private static readonly TimeSpan ControllerAttemptTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ControllerRetryDelay = TimeSpan.FromMilliseconds(100);

    private static async Task WaitForControllerReadyAsync(
        IClashApiClient clashApiClient,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= ControllerReadyAttempts; attempt++)
        {
            using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptTimeout.CancelAfter(ControllerAttemptTimeout);
            try
            {
                using var response = await clashApiClient.GetUsAutoProxyAsync(attemptTimeout.Token)
                    .ConfigureAwait(false);
                return;
            }
            catch (HttpRequestException exception) when (
                attempt < ControllerReadyAttempts && IsRetryableControllerError(exception))
            {
                await Task.Delay(ControllerRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                attempt < ControllerReadyAttempts && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(ControllerRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsRetryableControllerError(HttpRequestException exception) =>
        exception.StatusCode is null or
            HttpStatusCode.RequestTimeout or
            HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout;

    /// <summary>
    /// Re-checks the current us-auto group without restarting sing-box or the TUN.
    /// sing-box's urltest group performs the route failover internally.
    /// </summary>
    public async Task RetestAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        using var retestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        retestTimeout.CancelAfter(_retestTimeout);
        var gateHeld = false;
        try
        {
            await _operationGate.WaitAsync(retestTimeout.Token).ConfigureAwait(false);
            gateHeld = true;
            if (_disposed || State != VpnConnectionState.Connected || _clashApiClient is null)
            {
                return;
            }

            using var proxy = await _clashApiClient.GetUsAutoProxyAsync(retestTimeout.Token)
                .ConfigureAwait(false);
            var pingMilliseconds = await _clashApiClient.GetUsAutoDelayAsync(retestTimeout.Token)
                .ConfigureAwait(false);
            SetPingMilliseconds(pingMilliseconds);
            SetLastError(null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            SetLastError("Network re-test timed out.");
        }
        catch (Exception exception)
        {
            // Keep the engine and TUN running; urltest chooses a healthy member silently.
            SetLastError($"Network re-test failed: {exception.Message}");
        }
        finally
        {
            if (gateHeld)
            {
                _operationGate.Release();
            }
        }
    }

    private void StartTelemetryMonitoring(IClashApiClient clashApiClient)
    {
        var cancellation = new CancellationTokenSource();
        _telemetryCancellation = cancellation;
        _trafficMonitorTask = MonitorTrafficAsync(clashApiClient, cancellation.Token);
        _pingMonitorTask = MonitorPingAsync(clashApiClient, cancellation.Token);
    }

    private async Task StopTelemetryMonitoringAsync()
    {
        var cancellation = _telemetryCancellation;
        var trafficTask = _trafficMonitorTask;
        var pingTask = _pingMonitorTask;
        _telemetryCancellation = null;
        _trafficMonitorTask = null;
        _pingMonitorTask = null;

        if (cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        try
        {
            var tasks = new[] { trafficTask, pingTask }.OfType<Task>().ToArray();
            if (tasks.Length > 0)
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown of the telemetry WebSocket and polling loop.
        }
        catch (WebSocketException)
        {
            // A socket may close while the engine is stopping.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private async Task MonitorTrafficAsync(IClashApiClient clashApiClient, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var socket = await clashApiClient.ConnectTrafficAsync(cancellationToken)
                    .ConfigureAwait(false);
                await ReadTrafficFramesAsync(socket, cancellationToken).ConfigureAwait(false);
                SetTraffic(null, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                SetTraffic(null, null);
            }

            try
            {
                await Task.Delay(TrafficReconnectDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task ReadTrafficFramesAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        using var frame = new MemoryStream();
        var discardFrame = false;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var received = await socket.ReceiveAsync(
                    buffer.AsMemory(0, buffer.Length),
                    cancellationToken).ConfigureAwait(false);

                if (received.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                if (received.MessageType != WebSocketMessageType.Text)
                {
                    discardFrame = !received.EndOfMessage;
                    if (!discardFrame)
                    {
                        frame.SetLength(0);
                    }
                    continue;
                }

                if (discardFrame)
                {
                    if (received.EndOfMessage)
                    {
                        discardFrame = false;
                        frame.SetLength(0);
                    }
                    continue;
                }

                if (frame.Length + received.Count > MaximumTrafficFrameBytes)
                {
                    frame.SetLength(0);
                    discardFrame = !received.EndOfMessage;
                    continue;
                }

                frame.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage)
                {
                    continue;
                }

                if (ClashTrafficSampleParser.TryParse(frame.ToArray(), out var sample))
                {
                    SetTraffic(sample);
                }
                frame.SetLength(0);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task MonitorPingAsync(IClashApiClient clashApiClient, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PingPollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                requestTimeout.CancelAfter(PingRequestTimeout);
                var pingMilliseconds = await clashApiClient.GetUsAutoDelayAsync(requestTimeout.Token)
                    .ConfigureAwait(false);
                SetPingMilliseconds(pingMilliseconds);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // Keep the engine running; a later poll or OS-triggered re-test can recover the reading.
                SetPingMilliseconds(null);
            }
        }
    }

    private void SetTraffic(ClashTrafficSample sample)
    {
        SetTraffic(ToMegabitsPerSecond(sample.DownBytes), ToMegabitsPerSecond(sample.UpBytes));
    }

    private void SetTraffic(double? downloadMbps, double? uploadMbps)
    {
        UpdateTelemetry(current => current with
        {
            DownloadMbps = downloadMbps,
            UploadMbps = uploadMbps
        });
    }

    private void SetPingMilliseconds(int? pingMilliseconds)
    {
        UpdateTelemetry(current => current with
        {
            PingMilliseconds = pingMilliseconds is >= 0 ? pingMilliseconds : null
        });
    }

    private void SetTelemetry(VpnTelemetrySnapshot telemetry)
    {
        VpnTelemetrySnapshot updated;
        lock (_telemetryLock)
        {
            if (_telemetry == telemetry)
            {
                return;
            }

            _telemetry = telemetry;
            updated = _telemetry;
        }

        RaiseTelemetryChanged(updated);
    }

    private void UpdateTelemetry(Func<VpnTelemetrySnapshot, VpnTelemetrySnapshot> update)
    {
        VpnTelemetrySnapshot updated;
        lock (_telemetryLock)
        {
            updated = update(_telemetry);
            if (_telemetry == updated)
            {
                return;
            }

            _telemetry = updated;
        }

        RaiseTelemetryChanged(updated);
    }

    private static double ToMegabitsPerSecond(long bytesPerSecond) =>
        bytesPerSecond * 8d / 1_000_000d;

    private void RaiseTelemetryChanged(VpnTelemetrySnapshot snapshot)
    {
        var handlers = TelemetryChanged;
        if (handlers is null)
        {
            return;
        }

        var eventArgs = new VpnTelemetryChangedEventArgs(snapshot);
        foreach (EventHandler<VpnTelemetryChangedEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, eventArgs);
            }
            catch
            {
                // A UI subscriber must not interrupt the telemetry stream or engine lifecycle.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _networkMonitor.NetworkChanged -= OnNetworkChanged;
            _processRunner.UnexpectedExit -= OnUnexpectedProcessExit;
        }

        // If stopping fails, a later DisposeAsync/DisconnectAsync call can retry cleanup.
        await DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void OnUnexpectedProcessExit(object? sender, ProcessExitedEventArgs eventArgs)
    {
        _ = HandleUnexpectedProcessExitAsync(eventArgs);
    }

    private async Task HandleUnexpectedProcessExitAsync(ProcessExitedEventArgs eventArgs)
    {
        var gateHeld = false;
        try
        {
            await _operationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            gateHeld = true;
            if (_disposed || !_processStarted || _processInstanceId != eventArgs.ProcessInstanceId)
            {
                return;
            }

            await StopTelemetryMonitoringAsync().ConfigureAwait(false);
            _processStarted = false;
            _processInstanceId = null;
            _clashApiClient = null;
            SetTelemetry(VpnTelemetrySnapshot.Empty);
            SetLastError(eventArgs.ExitCode is int exitCode
                ? $"sing-box exited unexpectedly (exit code {exitCode})."
                : "sing-box exited unexpectedly.");
            SetState(VpnConnectionState.Disconnected);
        }
        catch (Exception exception)
        {
            SetLastError($"Could not process sing-box exit notification: {exception.Message}");
        }
        finally
        {
            if (gateHeld)
            {
                _operationGate.Release();
            }
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs eventArgs)
    {
        _ = RunNetworkRetestAsync();
    }

    private async Task RunNetworkRetestAsync()
    {
        try
        {
            await RetestAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            SetLastError($"Network re-test failed: {exception.Message}");
        }
    }

    private void SetState(VpnConnectionState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        RaiseStateChanged();
    }

    private void SetLastError(string? error)
    {
        if (string.Equals(LastError, error, StringComparison.Ordinal))
        {
            return;
        }

        LastError = error;
        RaiseLastErrorChanged();
    }

    private void RaiseStateChanged()
    {
        var handlers = StateChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch
            {
                // UI/event subscribers must not interrupt engine lifecycle transitions.
            }
        }
    }

    private void RaiseLastErrorChanged()
    {
        var handlers = LastErrorChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch
            {
                // UI/event subscribers must not interrupt engine lifecycle transitions.
            }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
