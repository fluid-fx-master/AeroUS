namespace AeroUS.Core.Engine;

/// <summary>
/// Indicates that sing-box could not bind the selected loopback Clash API port.
/// </summary>
public sealed class ClashApiPortConflictException : IOException
{
    public ClashApiPortConflictException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
