using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using AeroUS.Core.Engine;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace AeroUS.App;

/// <summary>
/// Owns AeroUS's notification-area icon and Connect/Disconnect/Exit menu.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TrayIconManager : IDisposable
{
    private readonly MainWindow _mainWindow;
    private readonly WinForms.ContextMenuStrip _contextMenu;
    private readonly WinForms.ToolStripMenuItem _connectItem;
    private readonly WinForms.ToolStripMenuItem _disconnectItem;
    private readonly WinForms.ToolStripMenuItem _exitItem;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private Drawing.Icon _currentIcon;
    private VpnConnectionState _connectionState = VpnConnectionState.Disconnected;
    private bool _disposed;

    public TrayIconManager(MainWindow mainWindow)
    {
        ArgumentNullException.ThrowIfNull(mainWindow);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The AeroUS notification-area icon is only available on Windows.");
        }

        _mainWindow = mainWindow;
        _connectItem = new WinForms.ToolStripMenuItem("Connect");
        _disconnectItem = new WinForms.ToolStripMenuItem("Disconnect");
        _exitItem = new WinForms.ToolStripMenuItem("Exit");
        _contextMenu = new WinForms.ContextMenuStrip();
        _contextMenu.Items.AddRange(
        [
            _connectItem,
            _disconnectItem,
            new WinForms.ToolStripSeparator(),
            _exitItem
        ]);

        _currentIcon = CreateStateIcon(_connectionState);
        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _currentIcon,
            Text = CreateToolTip(_connectionState),
            ContextMenuStrip = _contextMenu
        };

        _connectItem.Click += ConnectItem_Click;
        _disconnectItem.Click += DisconnectItem_Click;
        _exitItem.Click += ExitItem_Click;
        _notifyIcon.MouseDoubleClick += NotifyIcon_MouseDoubleClick;
        _mainWindow.ConnectRequested += MainWindow_ConnectRequested;
        _mainWindow.DisconnectRequested += MainWindow_DisconnectRequested;

        UpdateMenuState();
        _notifyIcon.Visible = true;
    }

    /// <summary>Raised for connect requests from either the window or the tray menu.</summary>
    public event EventHandler? ConnectRequested;

    /// <summary>Raised for disconnect requests from either the window or the tray menu.</summary>
    public event EventHandler? DisconnectRequested;

    public VpnConnectionState ConnectionState => _connectionState;

    /// <summary>Updates the window, menu availability, tooltip, and state-colored icon together.</summary>
    public void SetConnectionState(VpnConnectionState state)
    {
        if (!_mainWindow.Dispatcher.CheckAccess())
        {
            _ = _mainWindow.Dispatcher.BeginInvoke(new Action(() => SetConnectionState(state)));
            return;
        }

        if (_disposed)
        {
            return;
        }

        _connectionState = state;
        _mainWindow.SetConnectionState(state);
        UpdateMenuState();
        _notifyIcon.Text = CreateToolTip(state);

        var nextIcon = CreateStateIcon(state);
        var previousIcon = _currentIcon;
        _notifyIcon.Icon = nextIcon;
        _currentIcon = nextIcon;
        previousIcon.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _mainWindow.ConnectRequested -= MainWindow_ConnectRequested;
        _mainWindow.DisconnectRequested -= MainWindow_DisconnectRequested;
        _connectItem.Click -= ConnectItem_Click;
        _disconnectItem.Click -= DisconnectItem_Click;
        _exitItem.Click -= ExitItem_Click;
        _notifyIcon.MouseDoubleClick -= NotifyIcon_MouseDoubleClick;

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _contextMenu.Dispose();
        _currentIcon.Dispose();
    }

    private void ConnectItem_Click(object? sender, EventArgs e) => _mainWindow.RequestConnect();

    private void DisconnectItem_Click(object? sender, EventArgs e) => _mainWindow.RequestDisconnect();

    private void ExitItem_Click(object? sender, EventArgs e) => _mainWindow.ExitApplication();

    private void NotifyIcon_MouseDoubleClick(object? sender, WinForms.MouseEventArgs e)
    {
        if (e.Button == WinForms.MouseButtons.Left)
        {
            _mainWindow.RestoreFromTray();
        }
    }

    private void MainWindow_ConnectRequested(object? sender, EventArgs e)
    {
        if (_connectionState == VpnConnectionState.Disconnected && !_disposed)
        {
            ConnectRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void MainWindow_DisconnectRequested(object? sender, EventArgs e)
    {
        if (_connectionState == VpnConnectionState.Connected && !_disposed)
        {
            DisconnectRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void UpdateMenuState()
    {
        _connectItem.Enabled = _connectionState == VpnConnectionState.Disconnected;
        _disconnectItem.Enabled = _connectionState == VpnConnectionState.Connected;
    }

    private static string CreateToolTip(VpnConnectionState state) => state switch
    {
        VpnConnectionState.Connecting => "AeroUS - Connecting",
        VpnConnectionState.Connected => "AeroUS - Connected",
        _ => "AeroUS - Disconnected"
    };

    private static Drawing.Icon CreateStateIcon(VpnConnectionState state)
    {
        var color = state switch
        {
            VpnConnectionState.Connecting => Drawing.Color.FromArgb(244, 184, 91),
            VpnConnectionState.Connected => Drawing.Color.FromArgb(83, 216, 164),
            _ => Drawing.Color.FromArgb(88, 212, 244)
        };

        using var bitmap = new Drawing.Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var graphics = Drawing.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Drawing.Color.Transparent);

            using var haloBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(38, color));
            graphics.FillEllipse(haloBrush, 1, 1, 30, 30);

            using var ringPen = new Drawing.Pen(color, 2.5f);
            graphics.DrawEllipse(ringPen, 3.5f, 3.5f, 25f, 25f);

            using var centerBrush = new Drawing.SolidBrush(color);
            graphics.FillEllipse(centerBrush, 10, 10, 12, 12);

            using var highlightBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(230, 255, 255, 255));
            graphics.FillEllipse(highlightBrush, 12, 10, 4, 4);
        }

        var iconHandle = bitmap.GetHicon();
        try
        {
            return (Drawing.Icon)Drawing.Icon.FromHandle(iconHandle).Clone();
        }
        finally
        {
            _ = DestroyIcon(iconHandle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr iconHandle);
}
