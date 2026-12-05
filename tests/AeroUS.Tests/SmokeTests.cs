using NSubstitute;
using Xunit;

namespace AeroUS.Tests;

public interface IHealthProbe
{
    bool IsReady { get; }
}

public sealed class HealthProbeConsumer
{
    private readonly IHealthProbe _probe;

    public HealthProbeConsumer(IHealthProbe probe)
    {
        _probe = probe;
    }

    public bool IsReady => _probe.IsReady;
}

public sealed class SmokeTests
{
    [Fact]
    public void Sample_consumer_reads_the_substituted_health_probe()
    {
        var probe = Substitute.For<IHealthProbe>();
        probe.IsReady.Returns(true);

        var sut = new HealthProbeConsumer(probe);

        Assert.True(sut.IsReady);
    }
}
