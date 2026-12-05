using System.Net;
using System.Net.Sockets;
using AeroUS.Core.Engine;
using Xunit;

namespace AeroUS.Tests.Engine;

public sealed class PortAllocatorTests
{
    [Fact]
    public void Allocate_returns_a_free_loopback_port_and_a_url_safe_secret()
    {
        var credentials = new PortAllocator().Allocate();

        Assert.InRange(credentials.Port, IPEndPoint.MinPort + 1, IPEndPoint.MaxPort);
        Assert.Equal(43, credentials.Secret.Length);
        Assert.All(credentials.Secret, character =>
            Assert.True(char.IsAsciiLetterOrDigit(character) || character is '-' or '_'));

        using var listener = new TcpListener(IPAddress.Loopback, credentials.Port);
        listener.Start();
        listener.Stop();
    }

    [Fact]
    public void Allocate_generates_a_new_secret_for_each_session()
    {
        var allocator = new PortAllocator();

        var first = allocator.Allocate();
        var second = allocator.Allocate();

        Assert.NotEqual(first.Secret, second.Secret);
    }
}
