namespace AeroUS.Core.Engine;

/// <summary>Latest live measurements reported by the sing-box Clash API.</summary>
public sealed record VpnTelemetrySnapshot(
    double? DownloadMbps,
    double? UploadMbps,
    int? PingMilliseconds)
{
    public static VpnTelemetrySnapshot Empty { get; } = new(null, null, null);
}

public sealed class VpnTelemetryChangedEventArgs(VpnTelemetrySnapshot snapshot) : EventArgs
{
    public VpnTelemetrySnapshot Snapshot { get; } = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
}
