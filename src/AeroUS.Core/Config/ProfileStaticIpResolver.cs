using System.Net;
using System.Text.Json;

namespace AeroUS.Core.Config;

/// <summary>
/// Finds the one literal server IP shared by every member of the us-auto group.
/// Returns null rather than presenting a guessed or non-static address.
/// </summary>
public static class ProfileStaticIpResolver
{
    public static string? ResolveUsAutoServerIp(string? profileJson)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(profileJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetArray(root, "outbounds", out var outbounds))
            {
                return null;
            }

            var outboundByTag = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            JsonElement usAuto = default;
            foreach (var outbound in outbounds.EnumerateArray())
            {
                if (outbound.ValueKind != JsonValueKind.Object ||
                    !TryGetString(outbound, "tag", out var tag))
                {
                    continue;
                }

                outboundByTag.TryAdd(tag, outbound);
                if (string.Equals(tag, "us-auto", StringComparison.Ordinal))
                {
                    usAuto = outbound;
                }
            }

            if (usAuto.ValueKind != JsonValueKind.Object ||
                !TryGetString(usAuto, "type", out var groupType) ||
                !string.Equals(groupType, "urltest", StringComparison.Ordinal) ||
                !TryGetArray(usAuto, "outbounds", out var members))
            {
                return null;
            }

            var memberCount = 0;
            string? sharedAddress = null;
            foreach (var member in members.EnumerateArray())
            {
                if (member.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(member.GetString()))
                {
                    return null;
                }

                memberCount++;
                if (!outboundByTag.TryGetValue(member.GetString()!, out var outbound) ||
                    !TryGetString(outbound, "server", out var server) ||
                    !TryParseIpAddress(server, out var address))
                {
                    return null;
                }

                var normalizedAddress = address.ToString();
                if (sharedAddress is not null &&
                    !string.Equals(sharedAddress, normalizedAddress, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                sharedAddress = normalizedAddress;
            }

            return memberCount > 0 ? sharedAddress : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryParseIpAddress(string value, out IPAddress address)
    {
        var host = value.Trim();
        if (host.Length > 2 && host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
        }

        if (IPAddress.TryParse(host, out var parsed))
        {
            address = parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
            return true;
        }

        address = IPAddress.None;
        return false;
    }

    private static bool TryGetArray(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static bool TryGetString(JsonElement element, string name, out string value)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(property.GetString()))
        {
            value = property.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }
}
