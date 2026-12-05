using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Text.Json;
using AeroUS.Core.Abstractions;
using AeroUS.Core.Engine;
using Microsoft.Win32.SafeHandles;

namespace AeroUS.App.Platform;

/// <summary>
/// Runs sing-box in a Windows Job Object so the child process is terminated when
/// the runner is stopped or its owning application exits.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsJobObject : IProcessRunner, IDisposable, IAsyncDisposable
{
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformationClass = 9;
    // Let fail-fast sing-box startup errors (including a Clash API bind conflict) surface
    // before StartAsync reports a process instance to the engine.
    private static readonly TimeSpan StartupProbeWindow = TimeSpan.FromSeconds(2);
    private static readonly UTF8Encoding RuntimeConfigEncoding = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private Process? _process;
    private SafeJobHandle? _jobHandle;
    private Guid? _processInstanceId;
    private string? _runtimeConfigPath;
    private bool _processAssignedToJob;
    private bool _startInProgress;
    private bool _startupExitObserved;
    private bool _stopRequested;
    private bool _disposed;

    public WindowsJobObject()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows Job Objects are only available on Windows.");
        }
    }

    /// <inheritdoc />
    public event EventHandler<ProcessExitedEventArgs>? UnexpectedExit;

    /// <inheritdoc />
    public async Task<Guid> StartAsync(
        string configJson,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? runtimeConfigPath = null;
        Process? process = null;
        SafeJobHandle? jobHandle = null;
        var processStarted = false;
        var assignedToJob = false;
        var sessionRegistered = false;
        var processInstanceId = Guid.NewGuid();
        var output = new ProcessOutputBuffer();
        var processExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            ThrowIfDisposed();
            ThrowIfProcessIsAlreadyRunning();
            DeletePendingRuntimeConfig();

            var fullWorkingDirectory = Path.GetFullPath(workingDirectory);
            if (!Directory.Exists(fullWorkingDirectory))
            {
                throw new DirectoryNotFoundException("The sing-box working directory does not exist.");
            }

            var executablePath = Path.Combine(AppContext.BaseDirectory, "core", "sing-box.exe");
            if (!File.Exists(executablePath))
            {
                throw new FileNotFoundException(
                    "sing-box.exe was not found in the application's core directory. Run scripts/fetch-deps.ps1 first.",
                    executablePath);
            }

            runtimeConfigPath = Path.Combine(fullWorkingDirectory, "profile.runtime.json");
            lock (_stateLock)
            {
                _runtimeConfigPath = runtimeConfigPath;
            }

            await File.WriteAllTextAsync(
                runtimeConfigPath,
                configJson,
                RuntimeConfigEncoding,
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            jobHandle = CreateConfiguredJobObject();
            var startInfo = CreateStartInfo(executablePath, fullWorkingDirectory, runtimeConfigPath);
            process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };
            process.OutputDataReceived += (_, eventArgs) => output.Add(eventArgs.Data);
            process.ErrorDataReceived += (_, eventArgs) => output.Add(eventArgs.Data);
            process.Exited += (_, _) =>
            {
                processExited.TrySetResult();
                OnProcessExited(process);
            };

            lock (_stateLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_process is not null)
                {
                    throw new InvalidOperationException("A sing-box process is already running.");
                }

                _process = process;
                _jobHandle = jobHandle;
                _processInstanceId = processInstanceId;
                _processAssignedToJob = false;
                _startInProgress = true;
                _startupExitObserved = false;
                _stopRequested = false;
                _runtimeConfigPath = runtimeConfigPath;
                sessionRegistered = true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Start())
            {
                throw new InvalidOperationException("Windows did not start the sing-box process.");
            }

            processStarted = true;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            if (!NativeMethods.AssignProcessToJobObject(jobHandle, process.Handle))
            {
                var error = Marshal.GetLastWin32Error();
                if (process.HasExited)
                {
                    await WaitForProcessOutputAsync(process).ConfigureAwait(false);
                    ThrowForStartupExit(process, output, GetClashApiEndpoint(configJson));
                }

                throw new Win32Exception(error, "Could not assign sing-box to its Windows Job Object.");
            }

            assignedToJob = true;
            lock (_stateLock)
            {
                if (ReferenceEquals(_process, process))
                {
                    _processAssignedToJob = true;
                }
            }

            await WaitForStartupWindowAsync(process, processExited.Task, cancellationToken)
                .ConfigureAwait(false);

            bool exitedDuringStartup;
            lock (_stateLock)
            {
                exitedDuringStartup = _startupExitObserved || process.HasExited;
                if (!exitedDuringStartup)
                {
                    _startInProgress = false;
                }
            }

            if (exitedDuringStartup)
            {
                await WaitForProcessOutputAsync(process).ConfigureAwait(false);
                ThrowForStartupExit(process, output, GetClashApiEndpoint(configJson));
            }

            return processInstanceId;
        }
        catch (Exception startException)
        {
            try
            {
                await CleanupFailedStartAsync(
                    process,
                    jobHandle,
                    processStarted,
                    assignedToJob,
                    runtimeConfigPath,
                    sessionRegistered).ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                throw new IOException(
                    "sing-box startup failed and its partial process could not be fully cleaned up.",
                    new AggregateException(startException, cleanupException));
            }

            ExceptionDispatchInfo.Capture(startException).Throw();
            throw;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                _disposed = true;
            }

            await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        Process? process;
        SafeJobHandle? jobHandle;
        bool assignedToJob;
        string? runtimeConfigPath;

        lock (_stateLock)
        {
            process = _process;
            jobHandle = _jobHandle;
            assignedToJob = _processAssignedToJob;
            runtimeConfigPath = _runtimeConfigPath;

            if (process is not null)
            {
                _stopRequested = true;
                _startInProgress = false;
                _jobHandle = null;
            }
        }

        if (process is null)
        {
            DeleteRuntimeConfig(runtimeConfigPath);
            return;
        }

        if (assignedToJob && jobHandle is not null)
        {
            // Closing the last job handle terminates the assigned process tree.
            jobHandle.Dispose();
        }
        else
        {
            TryKillProcessTree(process);
        }

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        process.WaitForExit(); // Drain redirected output before disposing the Process object.
        CompleteSession(process, jobHandle, runtimeConfigPath, sessionRegistered: true);
    }

    private static void TryKillProcessTree(Process process)
    {
        if (process.HasExited)
        {
            return;
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            // The process exited between HasExited and Kill.
        }
        catch (Win32Exception) when (process.HasExited)
        {
            // The process exited between HasExited and Kill.
        }
    }

    private async Task CleanupFailedStartAsync(
        Process? process,
        SafeJobHandle? jobHandle,
        bool processStarted,
        bool assignedToJob,
        string? runtimeConfigPath,
        bool sessionRegistered)
    {
        if (sessionRegistered)
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_process, process))
                {
                    _stopRequested = true;
                    _startInProgress = false;
                    _processAssignedToJob = assignedToJob;
                }
            }
        }

        try
        {
            if (processStarted && process is not null)
            {
                if (assignedToJob && jobHandle is not null)
                {
                    jobHandle.Dispose();
                }
                else
                {
                    TryKillProcessTree(process);
                }

                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                process.WaitForExit();
            }
            else
            {
                jobHandle?.Dispose();
            }
        }
        catch
        {
            if (sessionRegistered)
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_process, process))
                    {
                        if (jobHandle?.IsClosed == true)
                        {
                            _jobHandle = null;
                        }

                        _processAssignedToJob = assignedToJob;
                        _stopRequested = true;
                    }
                }
            }

            throw;
        }

        CompleteSession(process, jobHandle, runtimeConfigPath, sessionRegistered);
    }

    private void CompleteSession(
        Process? process,
        SafeJobHandle? jobHandle,
        string? runtimeConfigPath,
        bool sessionRegistered)
    {
        lock (_stateLock)
        {
            if (sessionRegistered && ReferenceEquals(_process, process))
            {
                _process = null;
                _jobHandle = null;
                _processInstanceId = null;
                _processAssignedToJob = false;
                _startInProgress = false;
                _startupExitObserved = false;
                _stopRequested = false;
            }

            if (runtimeConfigPath is not null)
            {
                _runtimeConfigPath = runtimeConfigPath;
            }
        }

        process?.Dispose();
        jobHandle?.Dispose();
        DeleteRuntimeConfig(runtimeConfigPath);
    }

    private void OnProcessExited(Process process)
    {
        lock (_stateLock)
        {
            if (!ReferenceEquals(_process, process))
            {
                return;
            }

            if (_startInProgress)
            {
                _startupExitObserved = true;
                return;
            }

            if (_stopRequested)
            {
                return;
            }
        }

        // Do not dispose the Process object from inside its own Exited callback. Serializing
        // this cleanup with StartAsync/StopAsync also prevents an old exit from deleting a
        // runtime config written for a subsequent process instance.
        _ = Task.Run(() => CompleteUnexpectedExitAsync(process));
    }

    private async Task CompleteUnexpectedExitAsync(Process process)
    {
        ProcessExitedEventArgs? exitEventArgs = null;
        SafeJobHandle? jobHandle = null;
        string? runtimeConfigPath = null;
        var lifecycleGateHeld = false;

        try
        {
            await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            lifecycleGateHeld = true;

            lock (_stateLock)
            {
                if (!ReferenceEquals(_process, process) || _startInProgress || _stopRequested)
                {
                    return;
                }

                int? exitCode;
                try
                {
                    exitCode = process.ExitCode;
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException or Win32Exception)
                {
                    exitCode = null;
                }

                if (_processInstanceId is Guid instanceId)
                {
                    exitEventArgs = new ProcessExitedEventArgs(instanceId, exitCode);
                }

                jobHandle = _jobHandle;
                runtimeConfigPath = _runtimeConfigPath;
                _process = null;
                _jobHandle = null;
                _processInstanceId = null;
                _processAssignedToJob = false;
                _startInProgress = false;
                _startupExitObserved = false;
                _stopRequested = false;
            }

            process.Dispose();
            jobHandle?.Dispose();
            DeleteRuntimeConfigBestEffort(runtimeConfigPath);
        }
        catch
        {
            // Process-exit callbacks are fire-and-forget; lifecycle cleanup can be retried by StopAsync.
        }
        finally
        {
            if (lifecycleGateHeld)
            {
                _lifecycleGate.Release();
            }
        }

        // Do not invoke subscribers while holding the process lifecycle gate.
        if (exitEventArgs is not null)
        {
            RaiseUnexpectedExit(exitEventArgs);
        }
    }

    private async Task WaitForStartupWindowAsync(
        Process process,
        Task processExited,
        CancellationToken cancellationToken)
    {
        var delay = Task.Delay(StartupProbeWindow, cancellationToken);
        var completed = await Task.WhenAny(processExited, delay).ConfigureAwait(false);
        if (completed == delay)
        {
            await delay.ConfigureAwait(false);
        }

        if (completed == processExited || process.HasExited)
        {
            await WaitForProcessOutputAsync(process).ConfigureAwait(false);
        }
    }

    private static async Task WaitForProcessOutputAsync(Process process)
    {
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        process.WaitForExit();
    }

    private static void ThrowForStartupExit(
        Process process,
        ProcessOutputBuffer output,
        string? clashApiEndpoint)
    {
        int? exitCode;
        try
        {
            exitCode = process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            exitCode = null;
        }

        if (output.IsClashApiBindConflict(clashApiEndpoint))
        {
            throw new ClashApiPortConflictException(
                "sing-box could not bind the allocated local Clash API port.");
        }

        throw new InvalidOperationException(
            exitCode is int code
                ? $"sing-box exited during startup with exit code {code}."
                : "sing-box exited during startup.");
    }

    private static ProcessStartInfo CreateStartInfo(
        string executablePath,
        string workingDirectory,
        string runtimeConfigPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(runtimeConfigPath);
        return startInfo;
    }

    private static SafeJobHandle CreateConfiguredJobObject()
    {
        var jobHandle = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
        if (jobHandle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            jobHandle.Dispose();
            throw new Win32Exception(error, "Could not create a Windows Job Object for sing-box.");
        }

        var limits = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };

        if (!NativeMethods.SetInformationJobObject(
                jobHandle,
                JobObjectExtendedLimitInformationClass,
                ref limits,
                (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastWin32Error();
            jobHandle.Dispose();
            throw new Win32Exception(error, "Could not enable kill-on-close for the sing-box Job Object.");
        }

        return jobHandle;
    }

    private static string? GetClashApiEndpoint(string configJson)
    {
        try
        {
            using var document = JsonDocument.Parse(configJson);
            if (document.RootElement.TryGetProperty("experimental", out var experimental) &&
                experimental.ValueKind == JsonValueKind.Object &&
                experimental.TryGetProperty("clash_api", out var clashApi) &&
                clashApi.ValueKind == JsonValueKind.Object &&
                clashApi.TryGetProperty("external_controller", out var controller) &&
                controller.ValueKind == JsonValueKind.String)
            {
                return controller.GetString();
            }
        }
        catch (JsonException)
        {
            // Invalid configuration is reported by sing-box as a normal startup failure.
        }

        return null;
    }

    private void ThrowIfProcessIsAlreadyRunning()
    {
        lock (_stateLock)
        {
            if (_process is not null)
            {
                throw new InvalidOperationException("A sing-box process is already running.");
            }
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }

    private void DeletePendingRuntimeConfig()
    {
        string? path;
        lock (_stateLock)
        {
            path = _runtimeConfigPath;
        }

        DeleteRuntimeConfig(path);
    }

    private void DeleteRuntimeConfig(string? path)
    {
        if (path is null)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            lock (_stateLock)
            {
                _runtimeConfigPath = path;
            }

            throw new IOException("Could not remove the temporary runtime configuration file.", exception);
        }

        lock (_stateLock)
        {
            if (string.Equals(_runtimeConfigPath, path, StringComparison.OrdinalIgnoreCase))
            {
                _runtimeConfigPath = null;
            }
        }
    }

    private void DeleteRuntimeConfigBestEffort(string? path)
    {
        try
        {
            DeleteRuntimeConfig(path);
        }
        catch (IOException)
        {
            // The next StopAsync or StartAsync retries removal of this sensitive runtime file.
        }
    }

    private void RaiseUnexpectedExit(ProcessExitedEventArgs eventArgs)
    {
        var handlers = UnexpectedExit;
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler<ProcessExitedEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, eventArgs);
            }
            catch
            {
                // A subscriber must not interrupt cleanup of the process runner.
            }
        }
    }

    private sealed class ProcessOutputBuffer
    {
        private const int MaximumLines = 64;
        private readonly object _lock = new();
        private readonly Queue<string> _lines = new();

        public void Add(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (_lock)
            {
                _lines.Enqueue(line);
                while (_lines.Count > MaximumLines)
                {
                    _lines.Dequeue();
                }
            }
        }

        public bool IsClashApiBindConflict(string? endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return false;
            }

            lock (_lock)
            {
                return _lines.Any(line =>
                    line.Contains(endpoint, StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("listen", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("bind", StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        internal static extern SafeJobHandle CreateJobObjectW(IntPtr jobAttributes, string? name);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetInformationJobObject(
            SafeJobHandle jobHandle,
            int jobObjectInformationClass,
            ref JobObjectExtendedLimitInformation jobObjectInformation,
            uint jobObjectInformationLength);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool AssignProcessToJobObject(SafeJobHandle jobHandle, IntPtr processHandle);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr handle);
    }
}
