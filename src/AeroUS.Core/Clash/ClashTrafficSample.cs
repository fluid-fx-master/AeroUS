using System.Text.Json;

namespace AeroUS.Core.Clash;

/// <summary>Traffic transferred during the Clash API's most recent sampling interval.</summary>
public readonly record struct ClashTrafficSample(long UpBytes, long DownBytes);

/// <summary>Parses one sing-box Clash API /traffic JSON frame.</summary>
public static class ClashTrafficSampleParser
{
    public static bool TryParse(ReadOnlyMemory<byte> utf8Json, out ClashTrafficSample sample)
    {
        sample = default;
        try
        {
            using var document = JsonDocument.Parse(utf8Json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetNonNegativeInt64(root, "up", out var upBytes) ||
                !TryGetNonNegativeInt64(root, "down", out var downBytes))
            {
                return false;
            }

            sample = new ClashTrafficSample(upBytes, downBytes);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetNonNegativeInt64(JsonElement element, string name, out long value)
    {
        if (element.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt64(out value) && value >= 0)
        {
            return true;
        }

        value = 0;
        return false;
    }
}
