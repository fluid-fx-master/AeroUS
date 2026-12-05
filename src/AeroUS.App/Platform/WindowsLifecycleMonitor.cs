using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using AeroUS.Core.Abstractions;
using Microsoft.Win32;

namespace AeroUS.App.Platform;

/// <summary>
/// Turns Windows network-address changes and power resumes into a debounced
/// <see cref="INetworkMonitor.NetworkChanged"/> notification.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsLifecycleMonitor : INetworkMonitor, IDisposable
{
    private static readonly TimeSpan DefaultDebounceInterval = TimeSpan.FromMilliseconds(500);

    private readonly object _sync = new();
    private readonly TimeSpan _debounceInterval;
    private readonly System.Threading.Timer _debounceTimer;
    private bool _disposed;

    public WindowsLifecycleMonitor(TimeSpan? debounceInterval = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows lifecycle notifications are only available on Windows.");
        }

        _debounceInterval = debounceInterval ?? DefaultDebounceInterval;
        if (_debounceInterval <= TimeSpan.Zero ||
            _debounceInterval > TimeSpan.FromMilliseconds(uint.MaxValue - 1d))
        {
            throw new ArgumentOutOfRangeException(
                nameof(debounceInterval),
                "The debounce interval must be positive and supported by the system timer.");
        }

        _debounceTimer = new System.Threading.Timer(
            OnDebounceElapsed,
            state: null,
            dueTime: Timeout.InfiniteTimeSpan,
            period: Timeout.InfiniteTimeSpan);

        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        try
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }
        catch
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _debounceTimer.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public event EventHandler? NetworkChanged;

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _debounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _debounceTimer.Dispose();
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs eventArgs) => ScheduleNotification();

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs eventArgs)
    {
        // The network stack is most likely to need re-evaluation after the machine resumes.
        // Suspend and AC/battery status changes are not stable network states.
        if (eventArgs.Mode == PowerModes.Resume)
        {
            ScheduleNotification();
        }
    }

    private void ScheduleNotification()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            // Restarting a one-shot timer coalesces event bursts into one re-test.
            _debounceTimer.Change(_debounceInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        EventHandler? handlers;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            handlers = NetworkChanged;
        }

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
                // A subscriber must not terminate the timer callback or suppress other subscribers.
            }
        }
    }
}
