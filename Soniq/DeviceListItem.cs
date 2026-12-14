using Soniq.Audio;

namespace Soniq;

public class DeviceListItem
{
    public DeviceListItem(string id, string displayName, EndpointInfo endpoint)
    {
        Id = id;
        DisplayName = displayName;
        Endpoint = endpoint;
    }

    public string Id { get; }

    public string DisplayName { get; set; }

    public EndpointInfo Endpoint { get; }

    public override string ToString() => DisplayName;
}
