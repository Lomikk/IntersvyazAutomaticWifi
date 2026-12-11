using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Windows.Networking.Connectivity;

namespace IS74Wifi.Core;

/// <summary>Only physical-network candidates are eligible for direct authorization traffic.</summary>
public sealed record PhysicalAdapter(
    string Id,
    string Name,
    NetworkInterfaceType Type,
    bool IsUp,
    int IPv4Index,
    IPAddress? SourceIPv4,
    IReadOnlyList<IPAddress> DnsServers,
    bool HasGateway,
    string? Ssid,
    bool LooksVirtual = false)
{
    public bool CanConnect => IsUp && IPv4Index > 0 && SourceIPv4 is not null;
    public bool IsWifi => Type == NetworkInterfaceType.Wireless80211;
    public bool IsCampus => IsWifi && Ssid is not null && SsidPolicy.IsTarget(Ssid);
    public IPAddress? GatewayIPv4 { get; init; }
    public bool? HardwareInterface { get; init; }
    public bool? ConnectorPresent { get; init; }
    public bool? DhcpEnabled { get; init; }
}

public static class PhysicalAdapterSelection
{
    // "system" is an explicit legacy-route choice, never an automatic fallback.
    public const string SystemRoute = "system";

    private static readonly string[] VirtualMarkers =
    [
        "vpn", "wireguard", "wintun", "openvpn", "tap-windows", "tunnel",
        "tailscale", "zerotier", "hamachi", "hyper-v", "vmware", "virtualbox",
        "virtual ethernet", "loopback", "nordlynx"
    ];

    public static bool IsPhysicalCandidate(NetworkInterfaceType type, string name, string description) =>
        (type is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet or
                NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or
                NetworkInterfaceType.FastEthernetFx) &&
        !VirtualMarkers.Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase) ||
                                      description.Contains(marker, StringComparison.OrdinalIgnoreCase));

    public static bool LooksVirtual(
        NetworkInterfaceType type,
        string name,
        string description,
        int interfaceIndex)
    {
        var hasHardwareSignal = WindowsInterfaceHardware.TryGet(
            interfaceIndex,
            out var hardwareInterface,
            out _);
        return !IsPhysicalCandidate(type, name, description) ||
               hasHardwareSignal && !hardwareInterface;
    }

    /// <summary>Pure selection logic: a missing manually chosen adapter is never replaced.</summary>
    public static PhysicalAdapter? Select(IReadOnlyList<PhysicalAdapter> candidates, string? preferredId)
    {
        if (string.Equals(preferredId, SystemRoute, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var usable = candidates.Where(adapter => adapter.CanConnect).ToArray();
        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            // A manual selection may override a false-positive virtual-adapter heuristic.
            return usable.FirstOrDefault(adapter =>
                string.Equals(adapter.Id, preferredId, StringComparison.OrdinalIgnoreCase));
        }
        return usable.Where(adapter => !adapter.LooksVirtual && adapter.HardwareInterface != false)
            .OrderByDescending(adapter => adapter.HardwareInterface == true)
            .ThenByDescending(adapter => adapter.IsCampus)
            .ThenByDescending(adapter => adapter.HasGateway)
            .ThenByDescending(adapter => adapter.IsWifi)
            .ThenBy(adapter => adapter.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public static IReadOnlyList<PhysicalAdapter> Enumerate()
    {
        var ssidsByAdapter = new Dictionary<Guid, string>();
        try
        {
            foreach (var profile in NetworkInformation.GetConnectionProfiles())
            {
                var ssid = profile.WlanConnectionProfileDetails?.GetConnectedSsid();
                if (!string.IsNullOrWhiteSpace(ssid) && profile.NetworkAdapter is { } adapter)
                {
                    ssidsByAdapter[adapter.NetworkAdapterId] = ssid;
                }
            }
        }
        catch
        {
            // NetworkInformation may be unavailable under some Windows policies;
            // interface enumeration and a manual selection must still work.
        }

        var result = new List<PhysicalAdapter>();
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.NetworkInterfaceType is not (NetworkInterfaceType.Wireless80211 or
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or
                NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx))
            {
                continue;
            }
            try
            {
                var properties = network.GetIPProperties();
                var ipv4 = properties.UnicastAddresses
                    .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(address.Address) && !address.Address.Equals(IPAddress.Any) &&
                        address.DuplicateAddressDetectionState is DuplicateAddressDetectionState.Preferred or DuplicateAddressDetectionState.Deprecated)
                    .Select(address => address.Address)
                    .OrderByDescending(NetworkPathSnapshot.IsUsableAuthorizationAddress)
                    .FirstOrDefault();
                var ipv4Properties = properties.GetIPv4Properties();
                var index = ipv4Properties?.Index ?? 0;
                var dns = properties.DnsAddresses
                    .Where(address => address.AddressFamily == AddressFamily.InterNetwork &&
                                      !IPAddress.IsLoopback(address) &&
                                      !address.Equals(IPAddress.Any))
                    .Distinct()
                    .ToArray();
                var gatewayAddress = properties.GatewayAddresses
                    .Select(address => address.Address)
                    .FirstOrDefault(address =>
                        address.AddressFamily == AddressFamily.InterNetwork &&
                        !address.Equals(IPAddress.Any));
                var gateway = gatewayAddress is not null;
                string? ssid = null;
                if (Guid.TryParse(network.Id, out var guid))
                {
                    ssidsByAdapter.TryGetValue(guid, out ssid);
                    if (network.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                        network.OperationalStatus == OperationalStatus.Up &&
                        (string.IsNullOrWhiteSpace(ssid) || !NetworkPathSnapshot.IsUsableAuthorizationAddress(ipv4)))
                    {
                        // Prefer the actual association during DHCP settling.
                        // If WLAN access is denied, keep the advisory profile for
                        // display; WindowsDhcpRenewal requires native confirmation.
                        ssid = WindowsAssociatedSsid.Read(guid) ?? ssid;
                    }
                }
                var hasHardwareSignal = WindowsInterfaceHardware.TryGet(index, out var hardwareInterface, out var connectorPresent);
                var looksVirtual = LooksVirtual(network.NetworkInterfaceType, network.Name, network.Description, index);
                result.Add(new PhysicalAdapter(network.Id, network.Name, network.NetworkInterfaceType,
                    network.OperationalStatus == OperationalStatus.Up, index, ipv4, dns, gateway, ssid,
                    LooksVirtual: looksVirtual)
                {
                    GatewayIPv4 = gatewayAddress,
                    HardwareInterface = hasHardwareSignal ? hardwareInterface : null,
                    ConnectorPresent = hasHardwareSignal ? connectorPresent : null,
                    DhcpEnabled = ipv4Properties?.IsDhcpEnabled
                });
            }
            catch (NetworkInformationException)
            {
                // An unplugged adapter can disappear while enumerating it.
            }
        }
        return result;
    }
}
