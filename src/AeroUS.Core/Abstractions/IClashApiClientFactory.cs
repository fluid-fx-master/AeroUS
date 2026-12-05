using AeroUS.Core.Engine;

namespace AeroUS.Core.Abstractions;

public interface IClashApiClientFactory
{
    IClashApiClient Create(ClashApiCredentials credentials);
}
