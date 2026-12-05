using System.Text.Json.Nodes;
using AeroUS.Core.Config;
using AeroUS.Core.Engine;
using Xunit;

namespace AeroUS.Tests.Config;

public sealed class RuntimeConfigBuilderTests
{
    private const string Profile = """
        {
          "outbounds": [
            { "tag": "us-direct", "type": "vless", "server": "192.0.2.4" },
            { "tag": "bridge", "type": "vless", "server": "relay.example.com" },
            { "tag": "bridge-duplicate", "type": "trojan", "server": "RELAY.EXAMPLE.COM." },
            { "tag": "us-auto", "type": "urltest", "server": "ignored-urltest.example.com", "outbounds": ["us-direct"] },
            { "tag": "direct", "type": "direct", "server": "ignored-direct.example.com" }
          ],
          "route": {
            "rules": [
              { "action": "sniff" },
              { "protocol": "dns", "action": "hijack-dns" },
              { "ip_is_private": true, "outbound": "direct" }
            ]
          },
          "experimental": {
            "clash_api": {
              "external_controller": "127.0.0.1:9090",
              "secret": "old-secret",
              "default_mode": "rule"
            }
          }
        }
        """;

    private readonly RuntimeConfigBuilder _builder = new();

    [Fact]
    public void Build_injects_session_credentials_and_preserves_other_clash_api_settings()
    {
        var output = BuildObject(Profile);

        var clashApi = output["experimental"]!["clash_api"]!.AsObject();
        Assert.Equal("127.0.0.1:23456", clashApi["external_controller"]!.GetValue<string>());
        Assert.Equal("test-secret", clashApi["secret"]!.GetValue<string>());
        Assert.Equal("rule", clashApi["default_mode"]!.GetValue<string>());
    }

    [Fact]
    public void Build_adds_deduplicated_direct_host_rules_after_initial_action_rules()
    {
        var output = BuildObject(Profile);
        var rules = output["route"]!["rules"]!.AsArray();

        Assert.Equal(5, rules.Count);
        Assert.Equal("sniff", rules[0]!["action"]!.GetValue<string>());
        Assert.Equal("hijack-dns", rules[1]!["action"]!.GetValue<string>());
        Assert.Equal("192.0.2.4/32", rules[2]!["ip_cidr"]![0]!.GetValue<string>());
        Assert.Equal("direct", rules[2]!["outbound"]!.GetValue<string>());
        Assert.Equal("relay.example.com", rules[3]!["domain"]![0]!.GetValue<string>());
        Assert.Equal("direct", rules[3]!["outbound"]!.GetValue<string>());
        Assert.True(rules[4]!["ip_is_private"]!.GetValue<bool>());

        var serializedRules = output["route"]!["rules"]!.ToJsonString();
        Assert.DoesNotContain("ignored-urltest.example.com", serializedRules, StringComparison.Ordinal);
        Assert.DoesNotContain("ignored-direct.example.com", serializedRules, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_is_idempotent_for_generated_direct_rules()
    {
        var first = BuildObject(Profile);
        var second = BuildObject(first.ToJsonString());

        Assert.Equal(first["route"]!["rules"]!.AsArray().Count, second["route"]!["rules"]!.AsArray().Count);
    }

    [Fact]
    public void Build_promotes_a_server_direct_rule_ahead_of_an_earlier_conflicting_proxy_rule()
    {
        const string profile = """
            {
              "outbounds": [
                { "tag": "node", "type": "vless", "server": "vpn.example.com" }
              ],
              "route": {
                "rules": [
                  { "domain_suffix": ["example.com"], "outbound": "us-auto" },
                  { "domain": ["vpn.example.com"], "outbound": "direct" }
                ]
              }
            }
            """;

        var first = BuildObject(profile);
        var rules = first["route"]!["rules"]!.AsArray();

        Assert.Equal("direct", rules[0]!["outbound"]!.GetValue<string>());
        Assert.Equal("vpn.example.com", rules[0]!["domain"]![0]!.GetValue<string>());
        Assert.Equal("us-auto", rules[1]!["outbound"]!.GetValue<string>());

        var second = BuildObject(first.ToJsonString());
        Assert.Equal(rules.Count, second["route"]!["rules"]!.AsArray().Count);
    }

    [Fact]
    public void Build_does_not_treat_a_conditional_direct_rule_as_a_complete_server_exception()
    {
        const string profile = """
            {
              "outbounds": [
                { "tag": "node", "type": "vless", "server": "vpn.example.com" }
              ],
              "route": {
                "rules": [
                  { "domain": ["vpn.example.com"], "network": "tcp", "outbound": "direct" },
                  { "domain_suffix": ["example.com"], "outbound": "us-auto" }
                ]
              }
            }
            """;

        var output = BuildObject(profile);
        var rules = output["route"]!["rules"]!.AsArray();

        Assert.Equal("direct", rules[0]!["outbound"]!.GetValue<string>());
        Assert.Equal("vpn.example.com", rules[0]!["domain"]![0]!.GetValue<string>());
        Assert.False(rules[0]!.AsObject().ContainsKey("network"));
        Assert.Equal("tcp", rules[1]!["network"]!.GetValue<string>());
        Assert.Equal("us-auto", rules[2]!["outbound"]!.GetValue<string>());
    }

    [Fact]
    public void Build_adds_ipv6_server_as_a_host_route()
    {
        const string profile = """
            {
              "outbounds": [{ "tag": "node", "type": "vless", "server": "2001:db8::1" }],
              "route": { "rules": [] }
            }
            """;

        var output = BuildObject(profile);

        Assert.Equal("2001:db8::1/128", output["route"]!["rules"]![0]!["ip_cidr"]![0]!.GetValue<string>());
    }

    [Fact]
    public void Build_rejects_a_malformed_server_host()
    {
        const string profile = """
            {
              "outbounds": [{ "tag": "node", "type": "vless", "server": "https://node.example.com" }]
            }
            """;

        var exception = Assert.Throws<InvalidOperationException>(() => BuildObject(profile));

        Assert.Contains("invalid server host", exception.Message, StringComparison.Ordinal);
    }

    private JsonObject BuildObject(string profile) =>
        JsonNode.Parse(_builder.Build(profile, new ClashApiCredentials(23456, "test-secret")))!.AsObject();
}
