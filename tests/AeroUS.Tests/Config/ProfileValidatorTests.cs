using AeroUS.Core.Config;
using Xunit;

namespace AeroUS.Tests.Config;

public sealed class ProfileValidatorTests
{
    private const string ValidProfile = """
        {
          "inbounds": [
            { "type": "tun", "tag": "tun-in" }
          ],
          "outbounds": [
            { "tag": "us-auto", "type": "urltest", "outbounds": ["node-a"] }
          ],
          "route": {
            "rule_set": [
              {
                "tag": "geosite-ir",
                "type": "local",
                "format": "binary",
                "path": "rules/geosite-ir.srs"
              },
              {
                "tag": "geoip-ir",
                "type": "local",
                "format": "binary",
                "path": "rules/geoip-ir.srs"
              }
            ]
          }
        }
        """;

    private readonly ProfileValidator _validator = new();

    [Fact]
    public void Validate_accepts_a_profile_with_required_groups_and_rule_files()
    {
        using var directory = new TemporaryProfileDirectory();

        var result = _validator.Validate(ValidProfile, directory.Root);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Validate_reports_invalid_json()
    {
        using var directory = new TemporaryProfileDirectory();

        var result = _validator.Validate("{ not-json", directory.Root);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.Contains("JSON is invalid", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_requires_the_us_auto_urltest_group()
    {
        using var directory = new TemporaryProfileDirectory();
        var profile = ValidProfile.Replace("\"tag\": \"us-auto\"", "\"tag\": \"not-us-auto\"", StringComparison.Ordinal);

        var result = _validator.Validate(profile, directory.Root);

        Assert.Contains(result.Errors, error => error.Contains("tagged 'us-auto'", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_rejects_us_auto_with_a_non_urltest_type()
    {
        using var directory = new TemporaryProfileDirectory();
        var profile = ValidProfile.Replace("\"type\": \"urltest\"", "\"type\": \"selector\"", StringComparison.Ordinal);

        var result = _validator.Validate(profile, directory.Root);

        Assert.Contains(result.Errors, error => error.Contains("must have type 'urltest'", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_requires_a_tun_inbound()
    {
        using var directory = new TemporaryProfileDirectory();
        var profile = ValidProfile.Replace("\"type\": \"tun\"", "\"type\": \"mixed\"", StringComparison.Ordinal);

        var result = _validator.Validate(profile, directory.Root);

        Assert.Contains(result.Errors, error => error.Contains("type 'tun'", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_requires_both_rule_set_files_to_exist_relative_to_the_base_directory()
    {
        using var directory = new TemporaryProfileDirectory();
        File.Delete(directory.RulePath("geoip-ir.srs"));

        var result = _validator.Validate(ValidProfile, directory.Root);

        Assert.Contains(result.Errors, error => error.Contains("geoip-ir", StringComparison.Ordinal) &&
                                                  error.Contains("not found", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_rejects_a_required_rule_set_path_without_the_srs_extension()
    {
        using var directory = new TemporaryProfileDirectory();
        var profile = ValidProfile.Replace("rules/geoip-ir.srs", "rules/geoip-ir.json", StringComparison.Ordinal);

        var result = _validator.Validate(profile, directory.Root);

        Assert.Contains(result.Errors, error => error.Contains(".srs extension", StringComparison.Ordinal));
    }

    private sealed class TemporaryProfileDirectory : IDisposable
    {
        public TemporaryProfileDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "AeroUS.ProfileValidatorTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(Root, "rules"));
            File.WriteAllText(RulePath("geosite-ir.srs"), "test rule data");
            File.WriteAllText(RulePath("geoip-ir.srs"), "test rule data");
        }

        public string Root { get; }

        public string RulePath(string fileName) => Path.Combine(Root, "rules", fileName);

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
