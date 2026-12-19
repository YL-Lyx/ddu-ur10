using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DDU.UR10.Vision;

/// <summary>A local address a phone can reach.</summary>
public sealed record PhoneAddress(IPAddress Address, string Adapter, string Kind);

/// <summary>
/// Chooses the adapters the phone page is offered on: Wi-Fi (including the Windows Mobile Hotspot and
/// Internet Sharing on a Mac), Bluetooth and USB tethering. Chosen by adapter type and description, not by name, because adapter
/// names are localized. Wired Ethernet is never used: on the robot PC it is the robot network.
/// </summary>
public static class PhoneNetworks
{
    public static IReadOnlyList<PhoneAddress> Find()
    {
        var result = new List<PhoneAddress>();
        NetworkInterface[] adapters;
        try
        {
            adapters = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return result;
        }

        var mac = OperatingSystem.IsMacOS() ? MacNetworks.Adapters() : null;
        foreach (var nic in adapters)
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            string? kind = mac is null ? KindOf(nic) : KindOnMac(nic.Name, mac.GetValueOrDefault(nic.Name));
            if (kind is null) continue;
            IPInterfaceProperties props;
            try
            {
                props = nic.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }
            foreach (var u in props.UnicastAddresses)
            {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IsPrivate(u.Address)) result.Add(new PhoneAddress(u.Address, nic.Name, kind));
            }
        }
        // Internet Sharing last: virtual machines use the same kind of adapter.
        return result.OrderBy(a => a.Kind == Sharing).ToList();
    }

    const string Sharing = "Internet Sharing";

    /// <summary>The same for macOS, from the adapter's name (en0), type and title in System Settings.</summary>
    internal static string? KindOnMac(string name, (string? Type, string? Title) adapter)
    {
        string title = adapter.Title ?? "";
        if (adapter.Type == "IEEE80211") return "Wi-Fi";
        if (title.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)) return "Bluetooth";
        if (title.Contains("iPhone", StringComparison.OrdinalIgnoreCase) || title.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "USB tethering";
        return name.StartsWith("bridge1", StringComparison.Ordinal) && name.Length == 9 ? Sharing : null;   // bridge100, bridge101, ...
    }

    /// <summary>"Wi-Fi", "Bluetooth", "USB tethering", or null for adapters the phone is not offered on.</summary>
    internal static string? KindOf(NetworkInterface nic)
    {
        string d = nic.Description ?? "";
        if (d.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)) return "Bluetooth";
        if (d.Contains("Remote NDIS", StringComparison.OrdinalIgnoreCase) ||
            d.Contains("Apple Mobile Device Ethernet", StringComparison.OrdinalIgnoreCase)) return "USB tethering";
        if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) return "Wi-Fi";
        return null;
    }

    /// <summary>10/8, 172.16/12 or 192.168/16, as in phone_vision (not link-local, not loopback).</summary>
    public static bool IsPrivate(IPAddress a)
    {
        byte[] b = a.GetAddressBytes();
        if (b.Length != 4) return false;
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }
}
