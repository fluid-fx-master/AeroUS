using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using AeroUS.Core.Config;
using AeroUS.Core.Engine;

namespace AeroUS.App;

/// <summary>
/// Bridges the VPN engine's lifecycle and live Clash API measurements to the WPF shell.
/// Engine callbacks are marshalled onto the UI dispatcher before properties are changed.
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly VpnEngineService _vpnEngineService;
    private readonly Dispatcher _dispatcher;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly CancellationToken _lifetimeToken;

    private VpnConnectionState _connectionState;
    private VpnTelemetrySnapshot _telemetry;
    private string? _lastError;
    private int _operationInProgress;
    private bool _disposed;

    public MainViewModel(
        VpnEngineService vpnEngineService,
        string? profileJson,
        Dispatcher? dispatcher = null)
    {
        ArgumentNullException.ThrowIfNull(vpnEngineService);
        _vpnEngineService = vpnEngineService;
        _dispatcher = dispatcher ?? System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _lifetimeToken = _lifetimeCancellation.Token;
        StaticIpAddress = ProfileStaticIpResolver.ResolveUsAutoServerIp(profileJson);
        _connectionState = vpnEngineService.State;
        _telemetry = vpnEngineService.Telemetry;
        _lastError = vpnEngineService.LastError;

        _vpnEngineService.StateChanged += Engine_StateChanged;
        _vpnEngineService.LastErrorChanged += Engine_LastErrorChanged;
        _vpnEngineService.TelemetryChanged += Engine_TelemetryChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public VpnConnectionState ConnectionState => _connectionState;

    public string? StaticIpAddress { get; }

    public double? DownloadMbps => _telemetry.DownloadMbps;

    public double? UploadMbps => _telemetry.UploadMbps;

    public int? PingMilliseconds => _telemetry.PingMilliseconds;

    public string? LastError => _lastError;

    public bool IsOperationInProgress => Volatile.Read(ref _operationInProgress) != 0;

    public async Task ToggleConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (ConnectionState == VpnConnectionState.Connected)
        {
            await DisconnectAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (ConnectionState == VpnConnectionState.Disconnected)
        {
            await ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task ConnectAsync(CancellationToken cancellationToken = default) =>
        RunEngineOperationAsync(_vpnEngineService.ConnectAsync, cancellationToken);

    public Task DisconnectAsync(CancellationToken cancellationToken = default) =>
        RunEngineOperationAsync(_vpnEngineService.DisconnectAsync, cancellationToken);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetimeCancellation.Cancel();
        _vpnEngineService.StateChanged -= Engine_StateChanged;
        _vpnEngineService.LastErrorChanged -= Engine_LastErrorChanged;
        _vpnEngineService.TelemetryChanged -= Engine_TelemetryChanged;
        _lifetimeCancellation.Dispose();
    }

    private async Task RunEngineOperationAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        if (_disposed || Interlocked.CompareExchange(ref _operationInProgress, 1, 0) != 0)
        {
            return;
        }

        Dispatch(() =>
        {
            OnPropertyChanged(nameof(IsOperationInProgress));
            OnPropertyChanged(nameof(ConnectionState));
        });

        try
        {
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                _lifetimeToken,
                cancellationToken);
            await operation(linkedCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            _disposed || cancellationToken.IsCancellationRequested || _lifetimeToken.IsCancellationRequested)
        {
            // Cancellation is expected during application shutdown or when a caller cancels an operation.
        }
        catch (Exception exception)
        {
            var message = _vpnEngineService.LastError ?? exception.Message;
            Dispatch(() => SetLastError(message));
        }
        finally
        {
            Interlocked.Exchange(ref _operationInProgress, 0);
            Dispatch(() =>
            {
                OnPropertyChanged(nameof(IsOperationInProgress));
                OnPropertyChanged(nameof(ConnectionState));
            });
        }
    }

    private void Engine_StateChanged(object? sender, EventArgs eventArgs)
    {
        var state = _vpnEngineService.State;
        Dispatch(() => SetConnectionState(state));
    }

    private void Engine_LastErrorChanged(object? sender, EventArgs eventArgs)
    {
        var error = _vpnEngineService.LastError;
        Dispatch(() => SetLastError(error));
    }

    private void Engine_TelemetryChanged(object? sender, VpnTelemetryChangedEventArgs eventArgs)
    {
        Dispatch(() => SetTelemetry(eventArgs.Snapshot));
    }

    private void SetConnectionState(VpnConnectionState state)
    {
        if (_connectionState == state)
        {
            return;
        }

        _connectionState = state;
        OnPropertyChanged(nameof(ConnectionState));
    }

    private void SetLastError(string? error)
    {
        if (string.Equals(_lastError, error, StringComparison.Ordinal))
        {
            return;
        }

        _lastError = error;
        OnPropertyChanged(nameof(LastError));
    }

    private void SetTelemetry(VpnTelemetrySnapshot telemetry)
    {
        if (_telemetry == telemetry)
        {
            return;
        }

        _telemetry = telemetry;
        OnPropertyChanged(nameof(DownloadMbps));
        OnPropertyChanged(nameof(UploadMbps));
        OnPropertyChanged(nameof(PingMilliseconds));
    }

    private void Dispatch(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            action();
            return;
        }

        try
        {
            _ = _dispatcher.BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // The dispatcher is already shutting down.
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
