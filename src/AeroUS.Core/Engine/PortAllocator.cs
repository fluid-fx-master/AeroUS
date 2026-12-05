using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace AeroUS.Core.Engine;

/// <summary>
/// Chooses an available loopback TCP port and creates a high-entropy bearer secret.
/// </summary>
public sealed class PortAllocator
{
    private const int SecretLengthBytes = 32;

    /// <summary>
    /// Allocates a currently free loopback port and a 256-bit URL-safe secret.
    /// The temporary listener is released before returning so sing-box can bind the port.
    /// </summary>
    public ClashApiCredentials Allocate()
    {
        int port;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        var isListening = false;
        try
        {
            listener.Start();
            isListening = true;
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            if (isListening)
            {
                listener.Stop();
            }
        }

        var secretBytes = RandomNumberGenerator.GetBytes(SecretLengthBytes);
        try
        {
            var secret = Convert.ToBase64String(secretBytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');

            return new ClashApiCredentials(port, secret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }
}
