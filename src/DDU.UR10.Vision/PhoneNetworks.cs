using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DDU.UR10.Vision;

/// <summary>A local address a phone can reach.</summary>
public sealed record PhoneAddress(IPAddress Address, string Adapter, string Kind);

/// <summary>
/// Chooses the adapters the phone page is offered on: Wi-Fi (including the Windows Mobile Hotspot),
/// Bluetooth and USB tethering. Chosen by adapter type and description, not by name, because adapter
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

        foreach (var nic in adapters)
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            string? kind = KindOf(nic);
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
        return result;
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
