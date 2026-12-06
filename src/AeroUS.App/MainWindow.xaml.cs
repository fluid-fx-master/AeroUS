using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AeroUS.Core.Engine;
using MediaColor = System.Windows.Media.Color;

namespace AeroUS.App;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmsbtMainWindow = 2;

    private bool _allowClose;
    private bool _isIpRevealed;
    private string? _staticIpAddress;
    private VpnConnectionState _connectionState = VpnConnectionState.Disconnected;
    private MainViewModel? _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        RefreshIpAddressDisplay();
        SetConnectionState(VpnConnectionState.Disconnected);
    }

    public MainWindow(MainViewModel viewModel)
        : this()
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.PropertyChanged += ViewModel_PropertyChanged;
        SetStaticIpAddress(viewModel.StaticIpAddress);
        SetConnectionState(viewModel.ConnectionState);
        UpdateTelemetry(viewModel.DownloadMbps, viewModel.UploadMbps, viewModel.PingMilliseconds);
        if (viewModel.LastError is not null)
        {
            ShowProfileNotice("CONNECTION ERROR", [viewModel.LastError], isError: true);
        }
    }

    /// <summary>Raised when the user requests that the VPN engine connect.</summary>
    public event EventHandler? ConnectRequested;

    /// <summary>Raised when the user requests that the VPN engine disconnect.</summary>
    public event EventHandler? DisconnectRequested;

    /// <summary>
    /// Restores this window after it has been hidden in the notification area.
    /// The tray manager and the single-instance activation handler can share this path.
    /// </summary>
    public void RestoreFromTray()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(RestoreFromTray));
            return;
        }

        ShowInTaskbar = true;
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (!IsVisible)
        {
            Show();
        }

        Activate();
    }

    /// <summary>Exits AeroUS instead of applying the normal close-to-tray behavior.</summary>
    public void ExitApplication()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(ExitApplication));
            return;
        }

        _allowClose = true;
        Close();
    }

    /// <summary>Forwards a connect request from the notification-area menu.</summary>
    public void RequestConnect()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(RequestConnect));
            return;
        }

        if (_connectionState == VpnConnectionState.Disconnected)
        {
            ConnectRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Forwards a disconnect request from the notification-area menu.</summary>
    public void RequestDisconnect()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(RequestDisconnect));
            return;
        }

        if (_connectionState == VpnConnectionState.Connected)
        {
            DisconnectRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Displays setup guidance or profile-validation errors without closing the window.</summary>
    public void ShowProfileNotice(string title, IEnumerable<string> messages, bool isError)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(messages);
        var messageLines = messages
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Select(message => message.Trim())
            .ToArray();

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(
                new Action(() => ShowProfileNotice(title, messageLines, isError)));
            return;
        }

        if (messageLines.Length == 0)
        {
            ProfileNoticePanel.Visibility = Visibility.Collapsed;
            ConnectionHintPanel.Visibility = Visibility.Visible;
            return;
        }

        var noticeColor = isError
            ? MediaColor.FromRgb(255, 157, 132)
            : MediaColor.FromRgb(243, 201, 107);

        ProfileNoticeTitleText.Text = title;
        ProfileNoticeText.Text = string.Join(
            Environment.NewLine,
            messageLines.Select(message => $"• {message}"));
        ProfileNoticeTitleText.Foreground = new SolidColorBrush(noticeColor);
        ProfileNoticePanel.BorderBrush = new SolidColorBrush(
            MediaColor.FromArgb(112, noticeColor.R, noticeColor.G, noticeColor.B));
        ProfileNoticePanel.Background = new SolidColorBrush(
            MediaColor.FromArgb(42, noticeColor.R, noticeColor.G, noticeColor.B));
        ConnectionHintPanel.Visibility = Visibility.Collapsed;
        ProfileNoticePanel.Visibility = Visibility.Visible;
    }

    /// <summary>Updates the revealed endpoint IP. Invalid or missing values display as not connected.</summary>
    public void SetStaticIpAddress(string? ipAddress)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => SetStaticIpAddress(ipAddress)));
            return;
        }

        _staticIpAddress = IPAddress.TryParse(ipAddress, out var parsedAddress)
            ? parsedAddress.ToString()
            : null;
        RefreshIpAddressDisplay();
    }

    /// <summary>Updates the connection ring and the primary action label.</summary>
    public void SetConnectionState(VpnConnectionState state)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => SetConnectionState(state)));
            return;
        }

        _connectionState = state;
        var (accentColor, statusLabel, hint, actionLabel, canAct) = state switch
        {
            VpnConnectionState.Connecting => (
                MediaColor.FromRgb(244, 184, 91),
                "CONNECTING",
                "Starting the secure tunnel",
                "STARTING",
                false),
            VpnConnectionState.Connected => (
                MediaColor.FromRgb(83, 216, 164),
                "CONNECTED",
                "Your US tunnel is active",
                "DISCONNECT",
                true),
            _ => (
                MediaColor.FromRgb(88, 212, 244),
                "DISCONNECTED",
                "Your tunnel is not active",
                "CONNECT",
                true)
        };

        // Resource brushes may be frozen by WPF. Replace the shared resource rather than
        // mutating its Freezable instance; DynamicResource consumers in XAML follow the replacement.
        Resources["AccentBrush"] = new SolidColorBrush(accentColor);

        ConnectionStatusDot.Fill = new SolidColorBrush(accentColor);
        ConnectionStatusText.Text = statusLabel;
        ConnectionHintText.Text = hint;
        ConnectionActionText.Text = actionLabel;
        ConnectionActionButton.IsEnabled = canAct;
    }

    /// <summary>Updates the displayed transfer rates in Mbps and latency in milliseconds.</summary>
    public void UpdateTelemetry(double? downloadMbps, double? uploadMbps, int? pingMilliseconds)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(
                new Action(() => UpdateTelemetry(downloadMbps, uploadMbps, pingMilliseconds)));
            return;
        }

        DownloadValueText.Text = FormatRate(downloadMbps);
        UploadValueText.Text = FormatRate(uploadMbps);
        PingValueText.Text = pingMilliseconds is >= 0
            ? pingMilliseconds.Value.ToString(CultureInfo.CurrentCulture)
            : "—";
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        var viewModel = _viewModel;
        if (viewModel is null)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => ViewModel_PropertyChanged(sender, eventArgs)));
            return;
        }

        switch (eventArgs.PropertyName)
        {
            case nameof(MainViewModel.ConnectionState):
                SetConnectionState(viewModel.ConnectionState);
                break;
            case nameof(MainViewModel.StaticIpAddress):
                SetStaticIpAddress(viewModel.StaticIpAddress);
                break;
            case nameof(MainViewModel.DownloadMbps):
            case nameof(MainViewModel.UploadMbps):
            case nameof(MainViewModel.PingMilliseconds):
                UpdateTelemetry(viewModel.DownloadMbps, viewModel.UploadMbps, viewModel.PingMilliseconds);
                break;
            case nameof(MainViewModel.LastError):
                if (viewModel.LastError is null)
                {
                    ShowProfileNotice("CONNECTION ERROR", Array.Empty<string>(), isError: false);
                }
                else
                {
                    ShowProfileNotice("CONNECTION ERROR", [viewModel.LastError], isError: true);
                }
                break;
        }
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var windowHandle = new WindowInteropHelper(this).Handle;
        if (windowHandle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var useDarkMode = 1;
            _ = DwmSetWindowAttribute(
                windowHandle,
                DwmwaUseImmersiveDarkMode,
                ref useDarkMode,
                sizeof(int));

            // Mica is used on Windows 11; the dark, layered WPF surface is the fallback
            // on Windows 10 and on systems that do not support the system backdrop attribute.
            if (Environment.OSVersion.Version.Build >= 22000)
            {
                var backdropType = DwmsbtMainWindow;
                var backdropResult = DwmSetWindowAttribute(
                    windowHandle,
                    DwmwaSystemBackdropType,
                    ref backdropType,
                    sizeof(int));

                if (backdropResult >= 0)
                {
                    var fullClientFrame = new NativeMargins
                    {
                        Left = -1,
                        Right = -1,
                        Top = -1,
                        Bottom = -1
                    };
                    _ = DwmExtendFrameIntoClientArea(windowHandle, ref fullClientFrame);
                }
            }
        }
        catch (DllNotFoundException)
        {
            // Keep the WPF dark-surface fallback if DWM is unavailable.
        }
        catch (EntryPointNotFoundException)
        {
            // Older Windows builds may not expose one of the optional DWM entry points.
        }
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (AnimatedRingArc.RenderTransform is RotateTransform rotation)
        {
            rotation.BeginAnimation(
                RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromSeconds(12))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                });
        }

        if (PulseRing.RenderTransform is ScaleTransform pulseScale)
        {
            var pulse = new DoubleAnimation(0.97, 1.035, TimeSpan.FromSeconds(2.2))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            pulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
            pulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
            PulseRing.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(0.18, 0.38, TimeSpan.FromSeconds(2.2))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                });
        }
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            HideToTray();
        }
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        e.Cancel = true;
        HideToTray();
    }

    private void HeaderDragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // Ignore a lost mouse capture during a rapid window transition.
        }
    }

    private void IpRevealButton_Click(object sender, RoutedEventArgs e)
    {
        _isIpRevealed = !_isIpRevealed;
        RefreshIpAddressDisplay();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void CloseToTrayButton_Click(object sender, RoutedEventArgs e)
    {
        HideToTray();
    }

    private void ConnectionActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _ = _viewModel.ToggleConnectionAsync();
            return;
        }

        if (_connectionState == VpnConnectionState.Disconnected)
        {
            RequestConnect();
        }
        else if (_connectionState == VpnConnectionState.Connected)
        {
            RequestDisconnect();
        }
    }

    private void HideToTray()
    {
        ShowInTaskbar = false;
        Hide();
    }

    private void RefreshIpAddressDisplay()
    {
        IpAddressText.Text = _isIpRevealed
            ? _staticIpAddress ?? "Not connected"
            : "•••.•••.•••.•••";
        IpRevealButton.ToolTip = _isIpRevealed ? "Click to mask the IP address" : "Click to reveal the current IP address";
        AutomationProperties.SetName(
            IpRevealButton,
            _isIpRevealed ? "Hide the current IP address" : "Reveal the current IP address");
    }

    private static string FormatRate(double? rateMbps)
    {
        if (rateMbps is not { } value || !double.IsFinite(value) || value < 0)
        {
            return "—";
        }

        return value.ToString("0.00", CultureInfo.CurrentCulture);
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr windowHandle,
        int attribute,
        ref int attributeValue,
        int attributeSize);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmExtendFrameIntoClientArea(
        IntPtr windowHandle,
        ref NativeMargins margins);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMargins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }
}
