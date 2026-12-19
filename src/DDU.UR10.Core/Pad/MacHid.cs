using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DDU.UR10.Core.Os;

namespace DDU.UR10.Core.Pad;

/// <summary>
/// Game pads on macOS through IOKit, which is part of the system. Read access only: no output or feature report is sent.
/// The pad is opened shared, so macOS itself and other programs keep seeing it.
/// </summary>
[SupportedOSPlatform("macos")]
static class MacHid
{
    const string IoKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    const int NotPermitted = unchecked((int)0xE00002E2), ExclusiveAccess = unchecked((int)0xE00002C5);
    const int RunLoopFinished = 1;

    /// <summary>One HID device in the system's registry. <paramref name="Path"/> is made of the connection and the serial
    /// number (or the USB port), so it is the same again after the pad reconnects.</summary>
    internal sealed record Device(string Path, string Product, int VendorId, int ProductId, int UsagePage, int Usage, string Transport, int ReportLength);

    /// <summary>All HID devices, or only those of one vendor.</summary>
    public static List<Device> Devices(int vendor = 0)
    {
        var found = new List<Device>();
        Each(vendor, (device, _) => { found.Add(device); return true; });
        return found;
    }

    /// <summary>Walks the devices until <paramref name="visit"/> returns false. The service handle is only valid during the call.</summary>
    static void Each(int vendor, Func<Device, uint, bool> visit)
    {
        int error = IOServiceGetMatchingServices(0, IOServiceMatching("IOHIDDevice"), out uint iterator);   // releases the dictionary
        if (error != 0) throw new IOException($"The connected controllers could not be listed (0x{error:X8}).");
        try
        {
            uint service;
            while ((service = IOIteratorNext(iterator)) != 0)
            {
                try
                {
                    int vid = Number(service, "VendorID");
                    if (vendor != 0 && vid != vendor) continue;
                    string transport = Text(service, "Transport"), serial = Text(service, "SerialNumber");
                    string place = serial.Length > 0 ? serial : "location " + Number(service, "LocationID").ToString("X8", CultureInfo.InvariantCulture);
                    var device = new Device($"{transport} {vid:X4}:{Number(service, "ProductID"):X4} {place}", Text(service, "Product"), vid,
                        Number(service, "ProductID"), Number(service, "PrimaryUsagePage"), Number(service, "PrimaryUsage"), transport,
                        Number(service, "MaxInputReportSize"));
                    if (!visit(device, service)) return;
                }
                finally { IOObjectRelease(service); }
            }
        }
        finally { IOObjectRelease(iterator); }
    }

    /// <summary>
    /// Reads a device until the token is cancelled; throws when it disconnects. <paramref name="received"/> gets every report
    /// (byte 0 is the report ID), on the calling thread, in order and as it arrives.
    /// </summary>
    public static void Read(string path, string name, int reportLength, Action started, Action<ReadOnlyMemory<byte>> received, CancellationToken token)
    {
        nint device = 0;
        Each(0, (d, service) =>
        {
            if (d.Path != path) return true;
            device = IOHIDDeviceCreate(0, service);
            return false;
        });
        if (device == 0) throw new IOException($"The {name} disconnected");

        var managed = new byte[Math.Max(reportLength, 64)];
        nint buffer = Marshal.AllocHGlobal(managed.Length);
        bool removed = false, open = false;
        nint loop = CFRunLoopGetCurrent(), mode = CoreFoundation.Constant("kCFRunLoopDefaultMode");
        ReportCallback onReport = (_, result, _, _, _, report, length) =>
        {
            if (result != 0 || length <= 0) return;
            int n = (int)Math.Min(length, managed.Length);
            Marshal.Copy(report, managed, 0, n);
            try { received(managed.AsMemory(0, n)); } catch { /* must not unwind into the system */ }
        };
        RemovalCallback onRemoved = (_, _, _) => removed = true;
        try
        {
            int error = IOHIDDeviceOpen(device, 0);
            if (error != 0)
                throw new IOException(error switch
                {
                    NotPermitted => $"macOS does not let Rhino read the {name}. Allow Rhino in System Settings, Privacy & Security, Input Monitoring, then restart Rhino.",
                    ExclusiveAccess => $"Another program holds the {name}. Close it (for example Steam) and try again.",
                    _ => $"Cannot open the {name} (0x{error:X8})",
                });
            open = true;
            IOHIDDeviceRegisterInputReportCallback(device, buffer, managed.Length, onReport, 0);
            IOHIDDeviceRegisterRemovalCallback(device, onRemoved, 0);
            IOHIDDeviceScheduleWithRunLoop(device, loop, mode);
            started();
            while (!token.IsCancellationRequested)
            {
                int ended = CFRunLoopRunInMode(mode, 0.1, false);   // the callbacks run in here
                if (removed || ended == RunLoopFinished) throw new IOException($"The {name} disconnected");
            }
        }
        finally
        {
            if (open)
            {
                IOHIDDeviceUnscheduleFromRunLoop(device, loop, mode);
                IOHIDDeviceRegisterInputReportCallback(device, buffer, managed.Length, null, 0);
                IOHIDDeviceRegisterRemovalCallback(device, null, 0);
                IOHIDDeviceClose(device, 0);
            }
            CoreFoundation.Release(device);
            Marshal.FreeHGlobal(buffer);
            GC.KeepAlive(onReport);
            GC.KeepAlive(onRemoved);
        }
    }

    static T Property<T>(uint service, string key, Func<nint, T> read)
    {
        nint name = CoreFoundation.NewText(key), value = IORegistryEntryCreateCFProperty(service, name, 0, 0);
        CoreFoundation.Release(name);
        try { return read(value); }
        finally { if (value != 0) CoreFoundation.Release(value); }
    }

    static int Number(uint service, string key) => Property(service, key, CoreFoundation.Number);

    static string Text(uint service, string key) => Property(service, key, CoreFoundation.Text).Trim();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void ReportCallback(nint context, int result, nint sender, int type, uint reportId, nint report, nint length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void RemovalCallback(nint context, int result, nint sender);

    [DllImport(IoKit)] static extern nint IOServiceMatching([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(IoKit)] static extern int IOServiceGetMatchingServices(uint mainPort, nint matching, out uint iterator);
    [DllImport(IoKit)] static extern uint IOIteratorNext(uint iterator);
    [DllImport(IoKit)] static extern int IOObjectRelease(uint o);
    [DllImport(IoKit)] static extern nint IORegistryEntryCreateCFProperty(uint entry, nint key, nint allocator, uint options);
    [DllImport(IoKit)] static extern nint IOHIDDeviceCreate(nint allocator, uint service);
    [DllImport(IoKit)] static extern int IOHIDDeviceOpen(nint device, uint options);
    [DllImport(IoKit)] static extern int IOHIDDeviceClose(nint device, uint options);
    [DllImport(IoKit)] static extern void IOHIDDeviceRegisterInputReportCallback(nint device, nint report, nint length, ReportCallback? callback, nint context);
    [DllImport(IoKit)] static extern void IOHIDDeviceRegisterRemovalCallback(nint device, RemovalCallback? callback, nint context);
    [DllImport(IoKit)] static extern void IOHIDDeviceScheduleWithRunLoop(nint device, nint loop, nint mode);
    [DllImport(IoKit)] static extern void IOHIDDeviceUnscheduleFromRunLoop(nint device, nint loop, nint mode);

    [DllImport(CoreFoundation.Library)] static extern nint CFRunLoopGetCurrent();
    [DllImport(CoreFoundation.Library)] static extern int CFRunLoopRunInMode(nint mode, double seconds, [MarshalAs(UnmanagedType.U1)] bool returnAfterSourceHandled);
}
