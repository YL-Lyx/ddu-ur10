using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DDU.UR10.Core.Os;

namespace DDU.UR10.Vision;

/// <summary>What kind of adapter en0, en1, ... are, from macOS's System Configuration (.NET only knows the names).</summary>
[SupportedOSPlatform("macos")]
static class MacNetworks
{
    const string Sc = "/System/Library/Frameworks/SystemConfiguration.framework/SystemConfiguration";

    /// <summary>Adapter name (en0) to its type ("IEEE80211", "Ethernet", ...) and the title shown in System Settings ("Wi-Fi").</summary>
    public static Dictionary<string, (string Type, string Title)> Adapters()
    {
        var found = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        nint all = SCNetworkInterfaceCopyAll();
        if (all == 0) return found;
        try
        {
            for (nint i = 0, n = CFArrayGetCount(all); i < n; i++)
            {
                nint adapter = CFArrayGetValueAtIndex(all, i);
                string name = CoreFoundation.Text(SCNetworkInterfaceGetBSDName(adapter));
                if (name.Length > 0)
                    found[name] = (CoreFoundation.Text(SCNetworkInterfaceGetInterfaceType(adapter)),
                        CoreFoundation.Text(SCNetworkInterfaceGetLocalizedDisplayName(adapter)));
            }
        }
        finally { CoreFoundation.Release(all); }
        return found;
    }

    [DllImport(Sc)] static extern nint SCNetworkInterfaceCopyAll();
    [DllImport(Sc)] static extern nint SCNetworkInterfaceGetBSDName(nint adapter);
    [DllImport(Sc)] static extern nint SCNetworkInterfaceGetInterfaceType(nint adapter);
    [DllImport(Sc)] static extern nint SCNetworkInterfaceGetLocalizedDisplayName(nint adapter);
    [DllImport(CoreFoundation.Library)] static extern nint CFArrayGetCount(nint array);
    [DllImport(CoreFoundation.Library)] static extern nint CFArrayGetValueAtIndex(nint array, nint index);
}
