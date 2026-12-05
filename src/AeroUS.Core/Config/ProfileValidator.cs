using System.Security;
using System.Text.Json;

namespace AeroUS.Core.Config;

/// <summary>
/// Checks the AeroUS-specific portions of a sing-box profile before the engine starts.
/// This is not a replacement for sing-box's own configuration check.
/// </summary>
public sealed class ProfileValidator
{
    private static readonly string[] RequiredRuleSetTags = ["geosite-ir", "geoip-ir"];

    /// <summary>
    /// Validates JSON syntax, the required urltest group and TUN inbound, and the local
    /// Iranian binary rule-set files. Relative rule-set paths resolve from
    /// <paramref name="baseDirectory"/> (normally the engine's working directory).
    /// </summary>
    public ProfileValidationResult Validate(string? json, string baseDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        if (string.IsNullOrWhiteSpace(json))
        {
            return CreateResult("Profile JSON is empty.");
        }

        string fullBaseDirectory;
        try
        {
            fullBaseDirectory = Path.GetFullPath(baseDirectory);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or NotSupportedException or SecurityException)
        {
            return CreateResult("The profile base directory is invalid.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow
            });
        }
        catch (JsonException exception)
        {
            return CreateResult($"Profile JSON is invalid: {exception.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return CreateResult("The profile root must be a JSON object.");
            }

            var errors = new List<string>();
            ValidateUsAutoGroup(root, errors);
            ValidateTunInbound(root, errors);
            ValidateRequiredRuleSets(root, fullBaseDirectory, errors);
            return new ProfileValidationResult(errors);
        }
    }

    private static void ValidateUsAutoGroup(JsonElement root, ICollection<string> errors)
    {
        if (!TryGetArray(root, "outbounds", out var outbounds))
        {
            errors.Add("The profile must define an outbounds array containing the 'us-auto' urltest group.");
            return;
        }

        var matches = new List<JsonElement>();
        foreach (var outbound in outbounds.EnumerateArray())
        {
            if (outbound.ValueKind == JsonValueKind.Object &&
                TryGetNonEmptyString(outbound, "tag", out var tag) &&
                string.Equals(tag, "us-auto", StringComparison.Ordinal))
            {
                matches.Add(outbound);
            }
        }

        if (matches.Count == 0)
        {
            errors.Add("The profile must define an outbound tagged 'us-auto'.");
            return;
        }

        if (matches.Count > 1)
        {
            errors.Add("The profile must define exactly one outbound tagged 'us-auto'.");
            return;
        }

        var group = matches[0];
        if (!TryGetNonEmptyString(group, "type", out var type) ||
            !string.Equals(type, "urltest", StringComparison.Ordinal))
        {
            errors.Add("Outbound 'us-auto' must have type 'urltest'.");
        }

        if (!TryGetArray(group, "outbounds", out var members) || !ContainsNonEmptyString(members))
        {
            errors.Add("Outbound 'us-auto' must list at least one member in its 'outbounds' array.");
        }
    }

    private static void ValidateTunInbound(JsonElement root, ICollection<string> errors)
    {
        if (!TryGetArray(root, "inbounds", out var inbounds))
        {
            errors.Add("The profile must define an inbounds array containing a TUN inbound.");
            return;
        }

        foreach (var inbound in inbounds.EnumerateArray())
        {
            if (inbound.ValueKind == JsonValueKind.Object &&
                TryGetNonEmptyString(inbound, "type", out var type) &&
                string.Equals(type, "tun", StringComparison.Ordinal))
            {
                return;
            }
        }

        errors.Add("The profile must define at least one inbound with type 'tun'.");
    }

    private static void ValidateRequiredRuleSets(
        JsonElement root,
        string baseDirectory,
        ICollection<string> errors)
    {
        if (!TryGetProperty(root, "route", out var route) || route.ValueKind != JsonValueKind.Object)
        {
            errors.Add("The profile must define a route object with local Iranian rule sets.");
            return;
        }

        if (!TryGetArray(route, "rule_set", out var ruleSets))
        {
            errors.Add("The profile route must define a rule_set array.");
            return;
        }

        var matches = RequiredRuleSetTags.ToDictionary(
            tag => tag,
            _ => new List<JsonElement>(),
            StringComparer.Ordinal);

        foreach (var ruleSet in ruleSets.EnumerateArray())
        {
            if (ruleSet.ValueKind == JsonValueKind.Object &&
                TryGetNonEmptyString(ruleSet, "tag", out var tag) &&
                matches.TryGetValue(tag, out var entries))
            {
                entries.Add(ruleSet);
            }
        }

        foreach (var tag in RequiredRuleSetTags)
        {
            var entries = matches[tag];
            if (entries.Count == 0)
            {
                errors.Add($"Required local rule set '{tag}' is missing.");
                continue;
            }

            if (entries.Count > 1)
            {
                errors.Add($"Rule set tag '{tag}' must be defined exactly once.");
                continue;
            }

            var ruleSet = entries[0];
            if (!TryGetNonEmptyString(ruleSet, "type", out var type) ||
                !string.Equals(type, "local", StringComparison.Ordinal))
            {
                errors.Add($"Rule set '{tag}' must have type 'local'.");
            }

            if (!TryGetNonEmptyString(ruleSet, "format", out var format) ||
                !string.Equals(format, "binary", StringComparison.Ordinal))
            {
                errors.Add($"Rule set '{tag}' must have format 'binary'.");
            }

            if (!TryGetNonEmptyString(ruleSet, "path", out var path))
            {
                errors.Add($"Rule set '{tag}' must define a non-empty path.");
                continue;
            }

            if (!string.Equals(Path.GetExtension(path), ".srs", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Rule set '{tag}' path must use the .srs extension.");
                continue;
            }

            try
            {
                var fullPath = Path.GetFullPath(path, baseDirectory);
                if (!File.Exists(fullPath))
                {
                    errors.Add($"Rule set '{tag}' file was not found: '{path}'.");
                }
            }
            catch (Exception exception) when (
                exception is ArgumentException or IOException or NotSupportedException or SecurityException)
            {
                errors.Add($"Rule set '{tag}' has an invalid path.");
            }
        }
    }

    private static bool TryGetArray(JsonElement element, string propertyName, out JsonElement value)
    {
        if (TryGetProperty(element, propertyName, out value) && value.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    private static bool TryGetNonEmptyString(JsonElement element, string propertyName, out string value)
    {
        if (TryGetProperty(element, propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(property.GetString()))
        {
            value = property.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool ContainsNonEmptyString(JsonElement array)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                return true;
            }
        }

        return false;
    }

    private static ProfileValidationResult CreateResult(string error) =>
        new(new[] { error });
}
