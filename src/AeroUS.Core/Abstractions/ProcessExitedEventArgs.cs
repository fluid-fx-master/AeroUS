namespace AeroUS.Core.Abstractions;

/// <summary>
/// Identifies the process instance that exited so delayed notifications cannot affect a newer run.
/// </summary>
public sealed class ProcessExitedEventArgs : EventArgs
{
    public ProcessExitedEventArgs(Guid processInstanceId, int? exitCode)
    {
        if (processInstanceId == Guid.Empty)
        {
            throw new ArgumentException("A process instance identifier is required.", nameof(processInstanceId));
        }

        ProcessInstanceId = processInstanceId;
        ExitCode = exitCode;
    }

    public Guid ProcessInstanceId { get; }

    public int? ExitCode { get; }
}
