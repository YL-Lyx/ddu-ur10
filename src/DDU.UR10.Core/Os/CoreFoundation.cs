using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace DDU.UR10.Core.Os;

/// <summary>Text, numbers and memory of the macOS system libraries (Core Foundation).</summary>
[SupportedOSPlatform("macos")]
static class CoreFoundation
{
    public const string Library = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const uint Utf8 = 0x08000100;
    const int NumberInt = 9;

    [DllImport(Library, EntryPoint = "CFRelease")] public static extern void Release(nint o);

    /// <summary>The value of a constant of the library, such as kCFRunLoopDefaultMode.</summary>
    public static nint Constant(string name) => Marshal.ReadIntPtr(Symbol(name));

    /// <summary>The address of a variable of the library, such as kCFTypeDictionaryKeyCallBacks.</summary>
    public static nint Symbol(string name) => NativeLibrary.GetExport(NativeLibrary.Load(Library), name);

    /// <summary>A new CFString; the caller releases it.</summary>
    public static nint NewText(string text) => CFStringCreateWithCString(0, text, Utf8);

    /// <summary>The text of a CFString; "" for null and for other types.</summary>
    public static string Text(nint value)
    {
        if (value == 0 || CFGetTypeID(value) != CFStringGetTypeID()) return "";
        var buffer = new byte[(int)CFStringGetLength(value) * 4 + 1];
        return CFStringGetCString(value, buffer, buffer.Length, Utf8) ? Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0)) : "";
    }

    /// <summary>The value of a CFNumber; 0 for null and for other types.</summary>
    public static int Number(nint value) =>
        value != 0 && CFGetTypeID(value) == CFNumberGetTypeID() && CFNumberGetValue(value, NumberInt, out int n) ? n : 0;

    [DllImport(Library)] static extern nint CFGetTypeID(nint o);
    [DllImport(Library)] static extern nint CFNumberGetTypeID();
    [DllImport(Library)] static extern nint CFStringGetTypeID();
    [DllImport(Library)] static extern nint CFStringGetLength(nint text);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.U1)] static extern bool CFNumberGetValue(nint number, nint type, out int value);
    [DllImport(Library)] static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.U1)] static extern bool CFStringGetCString(nint text, byte[] buffer, nint size, uint encoding);
}
