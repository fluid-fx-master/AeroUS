using AeroUS.Core.Engine;

namespace AeroUS.Core.Abstractions;

/// <summary>
/// Starts and stops the sing-box child process. StopAsync must be safe when no process is running.
/// </summary>
public interface IProcessRunner
{
    /// <summary>
    /// Raised when a process that started successfully exits without a StopAsync request.
    /// Startup failures must be reported by StartAsync; a port bind failure should be
    /// reported as <see cref="ClashApiPortConflictException"/>. StartAsync returns a unique
    /// process-instance identifier, which must accompany the matching exit notification.
    /// </summary>
    event EventHandler<ProcessExitedEventArgs>? UnexpectedExit;

    /// <summary>
    /// Starts sing-box and returns a non-empty identifier unique to this process instance.
    /// On a Clash API bind conflict, cleans up the failed start and throws
    /// <see cref="ClashApiPortConflictException"/>.
    /// </summary>
    Task<Guid> StartAsync(string configJson, string workingDirectory, CancellationToken cancellationToken = default);

    /// <summary>Stops the current process and waits for it to exit; safe to call repeatedly.</summary>
    Task StopAsync(CancellationToken cancellationToken = default);
}
