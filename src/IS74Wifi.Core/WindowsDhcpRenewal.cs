using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;

namespace IS74Wifi.Core;

/// <summary>Adapter-scoped IPv4 renewal; no release, reconnect or system-route fallback.</summary>
public static unsafe class WindowsDhcpRenewal
{
    // ERROR_NOT_FOUND, ERROR_INVALID_DATA, ERROR_NOT_SUPPORTED.
    public const uint Skipped = 1168;

    public static uint Renew(NetworkPathSnapshot expected, Func<IReadOnlyList<NetworkPathSnapshot>> enumerate)
    {
        if (!OperatingSystem.IsWindows()) return 50;
        if (!Guid.TryParse(expected.AdapterId, out var guid)) return 13;
        using var lease = NamedSemaphoreLease.TryAcquire(@"Local\IS74Wifi.CSharp.DhcpRenew." + guid.ToString("N"));
        if (lease is null) return Skipped;
        uint length = 0;
        var result = GetInterfaceInfo(0, ref length);
        if (result != 122) return result == 0 ? Skipped : result;
        if (length < 4 || length > 1024 * 1024) return 13;
        var capacity = length;
        var table = Marshal.AllocHGlobal((int)length);
        try
        {
            result = GetInterfaceInfo(table, ref length);
            if (result != 0) return result;
            var count = Marshal.ReadInt32(table);
            // IP_INTERFACE_INFO: LONG count, followed by IP_ADAPTER_INDEX_MAP
            // (ULONG index + WCHAR name[128]).
            const int stride = 260;
            if (count < 0 || count > (capacity - 4) / stride) return 13;
            for (int i = 0; i < count; i++)
            {
                var entry = table + 4 + i * stride;
                if (Marshal.ReadInt32(entry) != expected.InterfaceIndex) continue;
                var name = new ReadOnlySpan<char>((void*)(entry + 4), 128);
                var end = name.IndexOf('\0');
                if (end >= 0) name = name[..end];
                var start = name.LastIndexOf('{');
                if (start < 0 || !Guid.TryParse(name[start..], out var mapped) || mapped != guid)
                    return 13;
                // Re-read selection, association, DHCP and address immediately
                // before making the blocking native call.
                if (!enumerate().Any(path => path.NeedsDhcpRecovery &&
                    DhcpRecoveryCoordinator.SameBinding(path, expected))) return Skipped;
                if (!string.Equals(WindowsAssociatedSsid.Read(guid), expected.Ssid, StringComparison.Ordinal))
                    return Skipped;
                return IpRenewAddress(entry);
            }
            return Skipped;
        }
        finally { Marshal.FreeHGlobal(table); }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetInterfaceInfo(nint table, ref uint length);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint IpRenewAddress(nint adapter);
}

/// <summary>Read the current WLAN association even before a WinRT network profile exists.</summary>
internal static class WindowsAssociatedSsid
{
    internal static string? Read(Guid id)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (WlanOpenHandle(2, 0, out _, out var handle) != 0) return null;
            try
            {
                // wlan_intf_opcode_current_connection, WLAN_CONNECTION_ATTRIBUTES.
                if (WlanQueryInterface(handle, ref id, 7, 0, out var size, out var data, out _) != 0)
                    return null;
                try
                {
                    if (data == 0 || size < 556 || Marshal.ReadInt32(data) != 1) return null;
                    var count = Marshal.ReadInt32(data, 520);
                    if (count is <= 0 or > 32) return null;
                    var bytes = new byte[count];
                    Marshal.Copy(data + 524, bytes, 0, count);
                    var ssid = Encoding.UTF8.GetString(bytes);
                    return AuthorizationConnectionSelection.IsValidSsid(ssid) ? ssid : null;
                }
                finally { WlanFreeMemory(data); }
            }
            finally { WlanCloseHandle(handle, 0); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint version, nint reserved, out uint negotiated, out nint handle);
    [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(nint handle, nint reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanQueryInterface(nint handle, ref Guid id, uint opcode, nint reserved, out uint size, out nint data, out uint type);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(nint memory);
}
