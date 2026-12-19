using System.Diagnostics;

namespace DDU.UR10.Core.Os;

/// <summary>Opens folders, files and web pages with the system's own programs, on Windows and macOS.</summary>
public static class OsShell
{
    /// <summary>The program <see cref="EditText"/> opens, for menus and messages.</summary>
    public static string TextEditor => OperatingSystem.IsMacOS() ? "TextEdit" : "Notepad";

    /// <summary>A keyboard shortcut as this system writes it: Ctrl+E or Cmd+E.</summary>
    public static string Shortcut(string key) => (OperatingSystem.IsMacOS() ? "Cmd+" : "Ctrl+") + key;

    /// <summary>A plain interface font that this system has.</summary>
    public static string UiFont => OperatingSystem.IsMacOS() ? "Helvetica Neue" : "Segoe UI";

    /// <summary>Shows a folder in Explorer or Finder; creates it when it is missing.</summary>
    public static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Start(FolderCommand(folder, OperatingSystem.IsMacOS()));
    }

    /// <summary>Opens a text file in <see cref="TextEditor"/>, whatever program its extension belongs to.</summary>
    public static void EditText(string file) => Start(TextCommand(file, OperatingSystem.IsMacOS()));

    /// <summary>Opens a web page in the default browser.</summary>
    public static void OpenUrl(string url) => Start(UrlCommand(url, OperatingSystem.IsMacOS()));

    internal static ProcessStartInfo FolderCommand(string folder, bool mac) => mac
        ? new ProcessStartInfo("/usr/bin/open", [folder])
        : new ProcessStartInfo(folder) { UseShellExecute = true };

    internal static ProcessStartInfo TextCommand(string file, bool mac) => mac
        ? new ProcessStartInfo("/usr/bin/open", ["-e", file])
        : new ProcessStartInfo("notepad.exe", $"\"{file}\"") { UseShellExecute = true };

    internal static ProcessStartInfo UrlCommand(string url, bool mac) => mac
        ? new ProcessStartInfo("/usr/bin/open", [url])
        : new ProcessStartInfo(url) { UseShellExecute = true };

    /// <summary>Selects a file in Explorer or Finder.</summary>
    public static void ShowFile(string file) => Start(ShowCommand(file, OperatingSystem.IsMacOS()));

    internal static ProcessStartInfo ShowCommand(string file, bool mac) => mac
        ? new ProcessStartInfo("/usr/bin/open", ["-R", file])
        : new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"");

    /// <summary>macOS: opens a file with the program its type belongs to; false when there is none.</summary>
    public static bool OpenOnMac(string file)
    {
        using var p = Process.Start(new ProcessStartInfo("/usr/bin/open", [file]));
        return p is not null && p.WaitForExit(10_000) && p.ExitCode == 0;
    }

    static void Start(ProcessStartInfo command)
    {
        using var p = Process.Start(command);
    }
}
