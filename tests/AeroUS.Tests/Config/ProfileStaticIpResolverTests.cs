using AeroUS.Core.Config;
using Xunit;

namespace AeroUS.Tests.Config;

public sealed class ProfileStaticIpResolverTests
{
    [Fact]
    public void ResolveUsAutoServerIp_returns_the_shared_final_server_ip()
    {
        const string profile = """
            {
              "outbounds": [
                { "tag": "direct-a", "type": "vless", "server": "203.0.113.8" },
                { "tag": "bridge", "type": "vless", "server": "bridge.example.com" },
                { "tag": "direct-b", "type": "hysteria2", "server": "203.0.113.8" },
                { "tag": "us-auto", "type": "urltest", "outbounds": ["direct-a", "direct-b"] }
              ]
            }
            """;

        Assert.Equal("203.0.113.8", ProfileStaticIpResolver.ResolveUsAutoServerIp(profile));
    }

    [Fact]
    public void ResolveUsAutoServerIp_returns_null_if_group_members_do_not_share_one_literal_ip()
    {
        const string profile = """
            {
              "outbounds": [
                { "tag": "node-a", "type": "vless", "server": "203.0.113.8" },
                { "tag": "node-b", "type": "vless", "server": "203.0.113.9" },
                { "tag": "us-auto", "type": "urltest", "outbounds": ["node-a", "node-b"] }
              ]
            }
            """;

        Assert.Null(ProfileStaticIpResolver.ResolveUsAutoServerIp(profile));
    }

    [Fact]
    public void ResolveUsAutoServerIp_returns_null_for_domain_hosts_or_invalid_profiles()
    {
        const string profile = """
            {
              "outbounds": [
                { "tag": "node-a", "type": "vless", "server": "node.example.com" },
                { "tag": "us-auto", "type": "urltest", "outbounds": ["node-a"] }
              ]
            }
            """;

        Assert.Null(ProfileStaticIpResolver.ResolveUsAutoServerIp(profile));
        Assert.Null(ProfileStaticIpResolver.ResolveUsAutoServerIp("{ invalid-json"));
        Assert.Null(ProfileStaticIpResolver.ResolveUsAutoServerIp(null));
    }
}
