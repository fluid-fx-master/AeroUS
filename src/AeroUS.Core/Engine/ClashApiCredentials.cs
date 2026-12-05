namespace AeroUS.Core.Engine;

/// <summary>
/// Local Clash API endpoint credentials for a single AeroUS engine session.
/// </summary>
public sealed record ClashApiCredentials(int Port, string Secret);
