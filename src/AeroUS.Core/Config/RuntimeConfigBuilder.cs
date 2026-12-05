using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using AeroUS.Core.Engine;

namespace AeroUS.Core.Config;

/// <summary>
/// Produces the per-run sing-box configuration without modifying the saved profile.
/// </summary>
public sealed class RuntimeConfigBuilder
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>
    /// Injects this session's local Clash API credentials and direct-route exceptions
    /// for every configured outbound server.
    /// </summary>
    public string Build(string profileJson, ClashApiCredentials credentials)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileJson);
        ArgumentNullException.ThrowIfNull(credentials);

        if (credentials.Port is <= IPEndPoint.MinPort or > IPEndPoint.MaxPort)
        {
            throw new ArgumentOutOfRangeException(nameof(credentials), "The Clash API port must be between 1 and 65535.");
        }

        if (string.IsNullOrWhiteSpace(credentials.Secret))
        {
            throw new ArgumentException("The Clash API bearer secret must not be empty.", nameof(credentials));
        }

        var parsed = JsonNode.Parse(profileJson, documentOptions: new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow
        });
        if (parsed is not JsonObject root)
        {
            throw new InvalidOperationException("The profile root must be a JSON object.");
        }

        var outbounds = root["outbounds"] as JsonArray
            ?? throw new InvalidOperationException("The profile must contain an outbounds array.");
        var experimental = GetOrCreateObject(root, "experimental");
        var clashApi = GetOrCreateObject(experimental, "clash_api");
        clashApi["external_controller"] = $"127.0.0.1:{credentials.Port}";
        clashApi["secret"] = credentials.Secret;

        var route = GetOrCreateObject(root, "route");
        var rules = GetOrCreateArray(route, "rules");
        AddDirectServerRules(outbounds, rules);

        return root.ToJsonString(SerializerOptions);
    }

    private static void AddDirectServerRules(JsonArray outbounds, JsonArray rules)
    {
        var selectors = ExtractServerSelectors(outbounds);
        var insertionIndex = 0;
        while (insertionIndex < rules.Count && IsInitialActionRule(rules[insertionIndex]))
        {
            insertionIndex++;
        }

        var ruleInsertionPoint = insertionIndex;
        foreach (var selector in selectors)
        {
            if (HasEquivalentDirectRuleBeforeAnyNonDirectRule(rules, selector, ruleInsertionPoint))
            {
                continue;
            }

            var selectorValues = new JsonArray(JsonValue.Create(selector.Value));
            var rule = new JsonObject
            {
                [selector.PropertyName] = selectorValues,
                ["outbound"] = "direct"
            };
            rules.Insert(insertionIndex++, rule);
        }
    }

    private static IReadOnlyList<ServerSelector> ExtractServerSelectors(JsonArray outbounds)
    {
        var selectors = new List<ServerSelector>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var node in outbounds)
        {
            if (node is not JsonObject outbound)
            {
                throw new InvalidOperationException("Every outbound entry must be a JSON object.");
            }

            var type = ReadOptionalString(outbound, "type");
            if (string.Equals(type, "urltest", StringComparison.Ordinal) ||
                string.Equals(type, "direct", StringComparison.Ordinal))
            {
                continue;
            }

            if (!outbound.TryGetPropertyValue("server", out var serverNode))
            {
                continue;
            }

            if (serverNode is not JsonValue serverValue || !serverValue.TryGetValue<string>(out var server) ||
                string.IsNullOrWhiteSpace(server))
            {
                throw new InvalidOperationException("An outbound 'server' property must be a non-empty host name or IP address.");
            }

            var selector = CreateSelector(server, ReadOptionalString(outbound, "tag"));
            var key = $"{selector.PropertyName}:{selector.Value}";
            if (seen.Add(key))
            {
                selectors.Add(selector);
            }
        }

        return selectors;
    }

    private static ServerSelector CreateSelector(string server, string? outboundTag)
    {
        var host = server;
        if (host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
        }

        if (IPAddress.TryParse(host, out var address))
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
            {
                throw InvalidServer(server, outboundTag);
            }

            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            var prefixLength = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            return new ServerSelector("ip_cidr", $"{address}/{prefixLength}");
        }

        if (!string.Equals(server, server.Trim(), StringComparison.Ordinal) || server.Contains(':'))
        {
            throw InvalidServer(server, outboundTag);
        }

        var domain = server.EndsWith(".", StringComparison.Ordinal) ? server[..^1] : server;
        var hostNameType = Uri.CheckHostName(domain);
        if (string.IsNullOrWhiteSpace(domain) ||
            (hostNameType != UriHostNameType.Dns && hostNameType != UriHostNameType.Basic))
        {
            throw InvalidServer(server, outboundTag);
        }

        return new ServerSelector("domain", domain.ToLowerInvariant());
    }

    private static InvalidOperationException InvalidServer(string server, string? outboundTag)
    {
        var label = string.IsNullOrWhiteSpace(outboundTag) ? "outbound" : $"outbound '{outboundTag}'";
        return new InvalidOperationException($"The {label} has an invalid server host: '{server}'.");
    }

    private static bool HasEquivalentDirectRuleBeforeAnyNonDirectRule(
        JsonArray rules,
        ServerSelector selector,
        int startIndex)
    {
        // A matching direct rule only protects the server if it appears before every
        // non-direct route rule. A later exact rule may be shadowed by an earlier proxy rule.
        for (var index = startIndex; index < rules.Count; index++)
        {
            if (rules[index] is not JsonObject rule ||
                !string.Equals(ReadOptionalString(rule, "outbound"), "direct", StringComparison.Ordinal))
            {
                return false;
            }

            // Additional match fields (for example network=\"tcp\") make a direct rule
            // conditional, so it cannot replace the unconditional server exception.
            if (rule.Count != 2 ||
                !rule.ContainsKey("outbound") ||
                !rule.ContainsKey(selector.PropertyName) ||
                rule[selector.PropertyName] is not JsonArray values)
            {
                continue;
            }

            foreach (var value in values)
            {
                if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text) &&
                    string.Equals(text, selector.Value, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsInitialActionRule(JsonNode? node)
    {
        if (node is not JsonObject rule)
        {
            return false;
        }

        var action = ReadOptionalString(rule, "action");
        return string.Equals(action, "sniff", StringComparison.Ordinal) ||
               string.Equals(action, "hijack-dns", StringComparison.Ordinal);
    }

    private static JsonObject GetOrCreateObject(JsonObject parent, string propertyName)
    {
        if (parent[propertyName] is JsonObject value)
        {
            return value;
        }

        if (parent[propertyName] is not null)
        {
            throw new InvalidOperationException($"Profile property '{propertyName}' must be a JSON object.");
        }

        var created = new JsonObject();
        parent[propertyName] = created;
        return created;
    }

    private static JsonArray GetOrCreateArray(JsonObject parent, string propertyName)
    {
        if (parent[propertyName] is JsonArray value)
        {
            return value;
        }

        if (parent[propertyName] is not null)
        {
            throw new InvalidOperationException($"Profile property '{propertyName}' must be a JSON array.");
        }

        var created = new JsonArray();
        parent[propertyName] = created;
        return created;
    }

    private static string? ReadOptionalString(JsonObject jsonObject, string propertyName)
    {
        return jsonObject[propertyName] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;
    }

    private sealed record ServerSelector(string PropertyName, string Value);
}
