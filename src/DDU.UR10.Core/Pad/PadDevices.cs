using System.Diagnostics;
using System.Runtime.Versioning;

namespace DDU.UR10.Core.Pad;

public enum PadTransport { Usb, Bluetooth }

/// <summary>A connected DualSense found by <see cref="PadDevices.Find"/>.</summary>
public sealed record PadDeviceInfo(string Path, ushort VendorId, ushort ProductId, PadTransport Transport, int InputReportLength)
{
    public bool IsEdge => ProductId == DualSenseIds.EdgePid;
    public string Model => IsEdge ? "DualSense Edge" : "DualSense";
    public override string ToString() => $"{Model} over {(Transport == PadTransport.Usb ? "USB" : "Bluetooth")}";
}

/// <summary>USB vendor and product IDs accepted as a DualSense.</summary>
public static class DualSenseIds
{
    public const ushort SonyVid = 0x054C;
    public const ushort Pid = 0x0CE6;
    public const ushort EdgePid = 0x0DF2;
}

[SupportedOSPlatform("windows")]
public static class PadDevices
{
    const string BluetoothHidService = "{00001124-0000-1000-8000-00805f9b34fb}";

    /// <summary>
    /// All connected DualSense and DualSense Edge game-pad interfaces, USB first. Only the exact product IDs are accepted, so
    /// virtual pads (DS4Windows, DSX: 054C:05C4) and DualShock 4s are ignored. Opens each device without access rights
    /// (attributes and capabilities only); never reads a feature report.
    /// </summary>
    public static List<PadDeviceInfo> Find()
    {
        var found = new List<PadDeviceInfo>();
        foreach (string path in HidNative.HidInterfacePaths())
        {
            using var h = HidNative.CreateFileW(path, 0, HidNative.FileShareRead | HidNative.FileShareWrite, IntPtr.Zero,
                HidNative.OpenExisting, 0, IntPtr.Zero);
            if (h.IsInvalid) continue;
            var attributes = new HidNative.HiddAttributes { Size = System.Runtime.InteropServices.Marshal.SizeOf<HidNative.HiddAttributes>() };
            if (!HidNative.HidD_GetAttributes(h, ref attributes)) continue;
            if (attributes.VendorId != DualSenseIds.SonyVid || attributes.ProductId is not (DualSenseIds.Pid or DualSenseIds.EdgePid)) continue;
            if (!HidNative.HidD_GetPreparsedData(h, out IntPtr preparsed)) continue;
            HidNative.HidpCaps caps;
            try
            {
                if (HidNative.HidP_GetCaps(preparsed, out caps) != HidNative.HidpStatusSuccess) continue;
            }
            finally
            {
                HidNative.HidD_FreePreparsedData(preparsed);
            }
            if (caps.UsagePage != 0x01 || caps.Usage != 0x05) continue;   // Generic Desktop / Game Pad only
            bool bluetooth = path.Contains(BluetoothHidService, StringComparison.OrdinalIgnoreCase) || caps.InputReportByteLength == 78;
            found.Add(new PadDeviceInfo(path, attributes.VendorId, attributes.ProductId,
                bluetooth ? PadTransport.Bluetooth : PadTransport.Usb, caps.InputReportByteLength));
        }
        return found.OrderBy(d => d.Transport).ToList();   // USB wins
    }

    /// <summary>True while Steam runs: it may switch the pad's Bluetooth mode and turn pad input into mouse/keyboard.</summary>
    public static bool SteamRunning()
    {
        var p = Process.GetProcessesByName("steam");
        foreach (var x in p) x.Dispose();
        return p.Length > 0;
    }
}
