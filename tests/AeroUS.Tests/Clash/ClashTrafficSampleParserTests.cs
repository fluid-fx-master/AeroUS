using System.Text;
using AeroUS.Core.Clash;
using Xunit;

namespace AeroUS.Tests.Clash;

public sealed class ClashTrafficSampleParserTests
{
    [Fact]
    public void TryParse_reads_non_negative_upload_and_download_byte_deltas()
    {
        var json = Encoding.UTF8.GetBytes("{\"up\":125000,\"down\":250000}");

        var parsed = ClashTrafficSampleParser.TryParse(json, out var sample);

        Assert.True(parsed);
        Assert.Equal(125000, sample.UpBytes);
        Assert.Equal(250000, sample.DownBytes);
    }

    [Theory]
    [InlineData("{\"up\":-1,\"down\":0}")]
    [InlineData("{\"up\":1}")]
    [InlineData("not-json")]
    [InlineData("[]")]
    public void TryParse_rejects_invalid_or_negative_samples(string json)
    {
        Assert.False(ClashTrafficSampleParser.TryParse(Encoding.UTF8.GetBytes(json), out _));
    }
}
