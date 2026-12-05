using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AeroUS.App.Configuration;
using AeroUS.App.Platform;
using AeroUS.Core.Abstractions;
using AeroUS.Core.Clash;
using AeroUS.Core.Config;
using AeroUS.Core.Engine;
using MessageBox = System.Windows.MessageBox;

namespace AeroUS.App;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\AeroUS.SingleInstance";
    private const byte ActivateRequest = 1;
    private const int PipeConnectTimeoutMilliseconds = 3000;
    private static readonly string ActivationPipeName = CreateActivationPipeName();

    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private CancellationTokenSource? _activationServerCancellation;
    private Task? _activationServerTask;
    private TrayIconManager? _trayIconManager;
    private WindowsJobObject? _processRunner;
    private WindowsLifecycleMonitor? _networkMonitor;
    private HttpClient? _httpClient;
    private VpnEngineService? _vpnEngineService;
    private MainViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: false, SingleInstanceMutexName);
            try
            {
                _ownsSingleInstanceMutex = _singleInstanceMutex.WaitOne(millisecondsTimeout: 0);
            }
            catch (AbandonedMutexException)
            {
                // The previous owner exited without releasing; this thread now owns the mutex.
                _ownsSingleInstanceMutex = true;
            }

            if (!_ownsSingleInstanceMutex)
            {
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;

                if (!NotifyPrimaryInstance())
                {
                    MessageBox.Show(
                        "AeroUS is already running, but it could not be activated.",
                        "AeroUS",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }

                Shutdown();
                return;
            }

            _activationServerCancellation = new CancellationTokenSource();
            var serverCancellationToken = _activationServerCancellation.Token;
            _activationServerTask = Task.Run(() => RunActivationServerAsync(serverCancellationToken));

            var profileStartup = ProfileStartupService.Initialize(AppContext.BaseDirectory);
            // Keep the shell usable even when the profile is missing or invalid; the engine
            // will show its own validation error if Connect is requested.
            var profileJson = profileStartup.ProfileJson ?? string.Empty;
            _processRunner = new WindowsJobObject();
            _networkMonitor = new WindowsLifecycleMonitor();
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(10)
            };

            // Clash API credentials are generated per session by VpnEngineService, so the
            // factory creates a real authenticated ClashApiClient after each allocation.
            var clashApiClientFactory = new ClashApiClientFactory(_httpClient);
            _vpnEngineService = new VpnEngineService(
                _processRunner,
                _networkMonitor,
                clashApiClientFactory,
                new PortAllocator(),
                new ProfileValidator(),
                new RuntimeConfigBuilder(),
                profileJson,
                AppContext.BaseDirectory);
            _mainViewModel = new MainViewModel(_vpnEngineService, profileJson, Dispatcher);
            _mainViewModel.PropertyChanged += MainViewModel_PropertyChanged;

            var mainWindow = new MainWindow(_mainViewModel);
            MainWindow = mainWindow;
            if (profileStartup.Messages.Count > 0)
            {
                mainWindow.ShowProfileNotice(
                    profileStartup.NoticeTitle ?? "PROFILE SETUP",
                    profileStartup.Messages,
                    profileStartup.HasErrors);
            }

            _trayIconManager = new TrayIconManager(mainWindow);
            _trayIconManager.ConnectRequested += TrayIconManager_ConnectRequested;
            _trayIconManager.DisconnectRequested += TrayIconManager_DisconnectRequested;
            _trayIconManager.SetConnectionState(_vpnEngineService.State);
            mainWindow.Show();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"AeroUS could not start: {exception.Message}",
                "AeroUS",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _activationServerCancellation?.Cancel();
            try
            {
                _activationServerTask?.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown of the named-pipe listener.
            }
            catch (IOException)
            {
                // The listener may be interrupted while a client is disconnecting.
            }
            catch (ObjectDisposedException)
            {
                // The pipe was disposed as part of normal shutdown.
            }
        }
        finally
        {
            try
            {
                DisposeVpnRuntime();
            }
            finally
            {
                try
                {
                    _trayIconManager?.Dispose();
                }
                finally
                {
                    _trayIconManager = null;
                    _activationServerCancellation?.Dispose();

                    if (_ownsSingleInstanceMutex)
                    {
                        try
                        {
                            _singleInstanceMutex?.ReleaseMutex();
                        }
                        catch (ApplicationException)
                        {
                            // The OS releases ownership when this process exits even if shutdown is interrupted.
                        }
                    }

                    _singleInstanceMutex?.Dispose();
                    base.OnExit(e);
                }
            }
        }
    }

    private void MainViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(MainViewModel.ConnectionState) && _mainViewModel is not null)
        {
            _trayIconManager?.SetConnectionState(_mainViewModel.ConnectionState);
        }
    }

    private async void TrayIconManager_ConnectRequested(object? sender, EventArgs eventArgs)
    {
        if (_mainViewModel is not null)
        {
            await _mainViewModel.ConnectAsync();
        }
    }

    private async void TrayIconManager_DisconnectRequested(object? sender, EventArgs eventArgs)
    {
        if (_mainViewModel is not null)
        {
            await _mainViewModel.DisconnectAsync();
        }
    }

    private void DisposeVpnRuntime()
    {
        if (_trayIconManager is not null)
        {
            _trayIconManager.ConnectRequested -= TrayIconManager_ConnectRequested;
            _trayIconManager.DisconnectRequested -= TrayIconManager_DisconnectRequested;
        }

        if (_mainViewModel is not null)
        {
            _mainViewModel.PropertyChanged -= MainViewModel_PropertyChanged;
            TryCleanup(_mainViewModel.Dispose, "main view model");
        }

        TryCleanup(
            () => _vpnEngineService?.DisposeAsync().AsTask().GetAwaiter().GetResult(),
            "VPN engine");
        TryCleanup(
            () => _processRunner?.DisposeAsync().AsTask().GetAwaiter().GetResult(),
            "Windows Job Object process runner");
        TryCleanup(() => _networkMonitor?.Dispose(), "Windows lifecycle monitor");
        TryCleanup(() => _httpClient?.Dispose(), "Clash API HTTP client");

        _mainViewModel = null;
        _vpnEngineService = null;
        _processRunner = null;
        _networkMonitor = null;
        _httpClient = null;
    }

    private static void TryCleanup(Action cleanup, string resourceName)
    {
        try
        {
            cleanup();
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Could not clean up {resourceName}: {exception}");
        }
    }

    private async Task RunActivationServerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    ActivationPipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(5));

                var processIdBytes = BitConverter.GetBytes(Environment.ProcessId);
                await server.WriteAsync(processIdBytes.AsMemory(), requestTimeout.Token).ConfigureAwait(false);
                await server.FlushAsync(requestTimeout.Token).ConfigureAwait(false);

                var request = new byte[1];
                var bytesRead = await server.ReadAsync(request.AsMemory(), requestTimeout.Token)
                    .ConfigureAwait(false);
                if (bytesRead == 1 && request[0] == ActivateRequest)
                {
                    _ = Dispatcher.BeginInvoke(
                        DispatcherPriority.Normal,
                        new Action(ActivateMainWindow));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // Ignore a client that connected but did not finish the short activation handshake.
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    private void ActivateMainWindow()
    {
        var window = MainWindow;
        if (window is null)
        {
            return;
        }

        window.ShowInTaskbar = true;
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        if (!window.IsVisible)
        {
            window.Show();
        }

        window.Activate();
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            _ = SetForegroundWindow(handle);
        }
    }

    private static bool NotifyPrimaryInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                ActivationPipeName,
                PipeDirection.InOut);
            client.Connect(PipeConnectTimeoutMilliseconds);

            var processIdBytes = new byte[sizeof(int)];
            if (!ReadExactly(client, processIdBytes))
            {
                return false;
            }

            var primaryProcessId = BitConverter.ToInt32(processIdBytes, 0);
            if (primaryProcessId > 0)
            {
                // The second launch is foreground-eligible; grant that right to the primary UI.
                _ = AllowSetForegroundWindow((uint)primaryProcessId);
            }

            client.WriteByte(ActivateRequest);
            client.Flush();
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool ReadExactly(Stream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var bytesRead = stream.Read(buffer, offset, buffer.Length - offset);
            if (bytesRead == 0)
            {
                return false;
            }

            offset += bytesRead;
        }

        return true;
    }

    private static string CreateActivationPipeName()
    {
        using var process = Process.GetCurrentProcess();
        return $"AeroUS.SingleInstance.Activate.{process.SessionId}";
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);
}
